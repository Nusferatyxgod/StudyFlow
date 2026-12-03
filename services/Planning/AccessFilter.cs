using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
public sealed class AccessFilter(IHttpClientFactory clients) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        if(!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var auth) || !string.Equals(auth.Scheme,"Bearer",StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(auth.Parameter) || auth.Parameter.Length!=64)
            return Results.Unauthorized();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/session");
            request.Headers.Authorization=auth;
            using var response=await clients.CreateClient("identity").SendAsync(request,http.RequestAborted);
            if(response.StatusCode==HttpStatusCode.Unauthorized) return Results.Unauthorized();
            if(!response.IsSuccessStatusCode) return Results.Json(new { message="Сервис входа временно недоступен." },statusCode:503);
            var user=await response.Content.ReadFromJsonAsync<SessionUser>(http.RequestAborted);
            if(user is null) return Results.Unauthorized();
            if(user.Role == "student" || http.Request.Method!="GET" && user.Role is not ("dispatcher" or "admin")) return Results.StatusCode(403);
            return await next(context);
        }
        catch(HttpRequestException) { return Results.Json(new { message="Сервис входа временно недоступен." },statusCode:503); }
        catch(TaskCanceledException) when (!http.RequestAborted.IsCancellationRequested) { return Results.Json(new { message="Сервис входа временно недоступен." },statusCode:503); }
    }
    private record SessionUser(int Id,string Login,string DisplayName,string Role,DateTime ExpiresAt);
}
