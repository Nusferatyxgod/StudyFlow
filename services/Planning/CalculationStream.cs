using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

// События описывают действительно начатые этапы, без искусственных процентов.
static class CalculationStream
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private record Event(string Type, CalculationProgress? Progress = null, object? Data = null, int? Status = null);
    public static async Task Run(WorkloadCalculationInput input, WorkloadCalculation calculation, HttpContext http, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        http.Response.ContentType = "application/x-ndjson; charset=utf-8";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Response.Headers.CacheControl = "no-store";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workCt = cancellation.Token;
        var auth = http.Request.Headers.Authorization.ToString();
        var isolated = new DefaultHttpContext();
        isolated.Request.Headers.Authorization = auth;
        var channel = Channel.CreateBounded<Event>(new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
        var worker = Task.Run(async () =>
        {
            try
            {
                var result = await calculation.Preview(input, isolated, workCt, p => channel.Writer.TryWrite(new("progress", p)));
                var status = (result as IStatusCodeHttpResult)?.StatusCode ?? 200;
                var value = (result as IValueHttpResult)?.Value;
                channel.Writer.TryWrite(new(status is >= 200 and < 300 ? "result" : "error", Data: value, Status: status));
            }
            catch (OperationCanceledException) when (workCt.IsCancellationRequested) { }
            catch (TaskCanceledException) { channel.Writer.TryWrite(new("error", Data: new { message = "Зависимый сервис временно недоступен. Повторите запрос." }, Status: 503)); }
            catch (HttpRequestException) { channel.Writer.TryWrite(new("error", Data: new { message = "Зависимый сервис временно недоступен. Повторите запрос." }, Status: 503)); }
            catch (Exception ex) { loggerFactory.CreateLogger("CalculationStream").LogError(ex, "Ошибка предварительного расчёта."); channel.Writer.TryWrite(new("error", Data: new { message = "Не удалось выполнить расчёт. Повторите запрос." }, Status: 500)); }
            finally { channel.Writer.TryComplete(); }
        });
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(ct))
            {
                await http.Response.WriteAsync(JsonSerializer.Serialize(item, Json) + "\n", ct);
                await http.Response.Body.FlushAsync(ct);
            }
        }
        finally { cancellation.Cancel(); await worker; }
    }
}
