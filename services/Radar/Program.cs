using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using StudyFlow.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 8192);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<RadarStore>();
builder.Services.AddSingleton<AssignmentStore>();
builder.Services.AddHttpClient("identity", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Identity:BaseUrl"] ?? "http://localhost:5104/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});

var app = builder.Build();
app.UseExceptionHandler();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(RadarStore).Assembly);

var tasks = app.MapGroup("/api/radar").AddEndpointFilter<StudentAccessFilter>();
tasks.MapGet("/tasks", async (HttpContext http, RadarStore store, CancellationToken ct) =>
    Results.Ok(await store.ListAsync(StudentAccessFilter.UserId(http), ct)));
tasks.MapPost("/tasks", async Task<IResult> (TaskInput input, HttpContext http, RadarStore store, CancellationToken ct) =>
{
    var task = RadarStore.Validate(input.Title, input.Subject, input.DueDate, out var error);
    if (task is null) return Results.BadRequest(new { message = error });
    var saved = await store.CreateAsync(StudentAccessFilter.UserId(http), task, ct);
    return saved is null
        ? Results.Conflict(new { message = $"Можно сохранить не больше {RadarStore.Limit} задач. Удалите ненужные и попробуйте ещё раз." })
        : Results.Created($"/api/radar/tasks/{saved.Id}", saved);
});
tasks.MapPut("/tasks/{id:int}", async Task<IResult> (int id, TaskEdit input, HttpContext http, RadarStore store, CancellationToken ct) =>
{
    var task = RadarStore.Validate(input.Title, input.Subject, input.DueDate, out var error);
    if (task is null) return Results.BadRequest(new { message = error });
    if (input.Completed is not bool completed)
        return Results.BadRequest(new { message = "Укажите, выполнена ли задача." });
    var saved = await store.UpdateAsync(StudentAccessFilter.UserId(http), id, task, completed, ct);
    return saved is null ? Results.NotFound() : Results.Ok(saved);
});
tasks.MapDelete("/tasks/{id:int}", async Task<IResult> (int id, HttpContext http, RadarStore store, CancellationToken ct) =>
    await store.DeleteAsync(StudentAccessFilter.UserId(http), id, ct) ? Results.NoContent() : Results.NotFound());
tasks.MapGet("/group-assignments", async Task<IResult> (HttpContext http, IHttpClientFactory clients, AssignmentStore store, CancellationToken ct) =>
{
    var (group, failure) = await ReadIdentity<SelectedGroup>(clients, http, "api/auth/student-preferences", ct);
    if (failure is not null) return failure;
    return Results.Ok(group!.Group is { Length: > 0 } name ? await store.ForGroup(name, StudentAccessFilter.User(http), ct) : []);
});

tasks.MapPut("/group-assignments/{id:int}/progress", async Task<IResult> (int id, AssignmentProgress input,
    HttpContext http, IHttpClientFactory clients, AssignmentStore store, CancellationToken ct) =>
{
    if (input.Completed is not bool completed)
        return Results.BadRequest(new { message = "Укажите, выполнено ли задание." });
    var (group, failure) = await ReadIdentity<SelectedGroup>(clients, http, "api/auth/student-preferences", ct);
    if (failure is not null) return failure;
    if (group!.Group is not { Length: > 0 } name) return Results.NotFound();
    return await store.SetProgress(name, StudentAccessFilter.User(http), id, completed, ct)
        ? Results.NoContent() : Results.NotFound();
});

var teacher = app.MapGroup("/api/radar/teacher").AddEndpointFilterFactory((context, next) =>
    invocation => new StudentAccessFilter(invocation.HttpContext.RequestServices.GetRequiredService<IHttpClientFactory>(), "teacher")
        .InvokeAsync(invocation, next));
teacher.MapGet("/assignments", async (HttpContext http, AssignmentStore store, CancellationToken ct) =>
    Results.Ok(await store.ForTeacher(StudentAccessFilter.User(http), ct)));
teacher.MapPost("/workload", async Task<IResult> (LoadInput input, HttpContext http, IHttpClientFactory clients, AssignmentStore store, CancellationToken ct) =>
{
    var today = MoscowToday();
    if (!TryDue(input.DueDate, input.EstimatedMinutes, today, out var due)) return InvalidDue();
    var (scope, failure) = await CheckScope(clients, http, input.Group, input.Subject, ct);
    if (failure is not null) return failure;
    var preview = WorkloadAnalysis.Analyze(await store.Days(scope!.Group, due, ct), today, due, input.EstimatedMinutes);
    return Results.Ok(preview with { Alternatives = preview.Alternatives.Where(day => day.Date <= today.AddDays(90)).ToArray() });
});
teacher.MapPost("/assignments", async Task<IResult> (AssignmentInput input, HttpContext http, IHttpClientFactory clients, AssignmentStore store, CancellationToken ct) =>
{
    if (!TryDue(input.DueDate, input.EstimatedMinutes, MoscowToday(), out var due)) return InvalidDue();
    if (input.Title?.Trim() is not { Length: >= 1 and <= 120 } title || title.Any(char.IsControl) || input.Instructions?.Length > 1200)
        return Results.BadRequest(new { message = "Укажите название до 120 и описание до 1200 символов." });
    var (scope, failure) = await CheckScope(clients, http, input.Group, input.Subject, ct);
    if (failure is not null) return failure;
    var saved = await store.Create(StudentAccessFilter.User(http), scope!, input, due, ct);
    return saved is null ? Results.Conflict(new { message = "Достигнут лимит в 300 опубликованных заданий." })
        : Results.Created($"/api/radar/teacher/assignments/{saved.Id}", saved);
});
teacher.MapDelete("/assignments/{id:int}", async Task<IResult> (int id, HttpContext http, AssignmentStore store, CancellationToken ct) =>
    await store.Withdraw(StudentAccessFilter.User(http), id, ct) ? Results.NoContent() : Results.NotFound());

app.Run();

static DateOnly MoscowToday()
{
    var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));
}
static bool TryDue(string? dueDate, int minutes, DateOnly today, out DateOnly due) =>
    DateOnly.TryParseExact(dueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out due) &&
    due >= today && due <= today.AddDays(90) && minutes is >= 5 and <= 480;
static IResult InvalidDue() =>
    Results.BadRequest(new { message = "Выберите срок в ближайшие 90 дней и время выполнения от 5 до 480 минут." });
static async Task<(TeachingScope? Scope, IResult? Failure)> CheckScope(IHttpClientFactory clients, HttpContext http, string? group, string? subject, CancellationToken ct)
{
    var (scopes, failure) = await ReadIdentity<TeachingScope[]>(clients, http, "api/auth/teaching-scopes", ct);
    if (failure is not null) return (null, failure);
    var scope = scopes!.FirstOrDefault(scope => scope.Group == group && scope.Subject == subject);
    return scope is null ? (null, Results.StatusCode(403)) : (scope, null);
}
static async Task<(T? Value, IResult? Failure)> ReadIdentity<T>(IHttpClientFactory clients, HttpContext http, string path, CancellationToken ct) where T : class
{
    try
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = AuthenticationHeaderValue.Parse(http.Request.Headers.Authorization!);
        using var response = await clients.CreateClient("identity").SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return (null, Results.StatusCode((int)response.StatusCode));
        if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<T>(ct) is { } payload)
            return (payload, null);
    }
    catch (HttpRequestException) { }
    catch (JsonException) { }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    return (null, Results.Json(new { message = "Сервис входа временно недоступен." }, statusCode: 503));
}

record TaskInput(string? Title, string? Subject, string? DueDate);
record TaskEdit(string? Title, string? Subject, string? DueDate, bool? Completed);

record AssignmentProgress(bool? Completed);
