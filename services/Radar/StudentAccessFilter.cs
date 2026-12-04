using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

sealed class StudentAccessFilter(IHttpClientFactory clients) : IEndpointFilter
{
    private static readonly object UserKey = new();
    public static int UserId(HttpContext http) => (int)http.Items[UserKey]!;

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var auth) ||
            !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            auth.Parameter is not { Length: 64 } token || !token.All(Uri.IsHexDigit))
            return Results.Unauthorized();

        SessionUser? user;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/auth/session");
            request.Headers.Authorization = auth;
            using var response = await clients.CreateClient("identity").SendAsync(request, http.RequestAborted);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return Results.Unauthorized();
            if (!response.IsSuccessStatusCode) return IdentityUnavailable();
            user = await response.Content.ReadFromJsonAsync<SessionUser>(http.RequestAborted);
        }
        catch (HttpRequestException) { return IdentityUnavailable(); }
        catch (JsonException) { return IdentityUnavailable(); }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return IdentityUnavailable();
        }

        if (user is null || user.Id <= 0) return IdentityUnavailable();
        if (user.Role != "student") return Results.StatusCode(StatusCodes.Status403Forbidden);
        http.Items[UserKey] = user.Id;
        return await next(context);
    }

    private static IResult IdentityUnavailable() =>
        Results.Json(new { message = "Сервис входа временно недоступен. Повторите попытку." }, statusCode: 503);

    private sealed record SessionUser(int Id, string Role);
}
