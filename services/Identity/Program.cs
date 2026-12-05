using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using StudyFlow.Shared;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<PasswordHasher<string>>();
builder.Services.AddSingleton<Accounts>();
builder.Services.AddSingleton<ReleaseAccounts>();
builder.Services.AddSingleton<TeachingAccounts>();
builder.Services.AddSingleton<ManagedTeaching>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("register", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
const string browserSessionCookie = "studyflow_session";
var app = builder.Build();
app.UseExceptionHandler();
app.UseRateLimiter();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(Accounts).Assembly);
if (builder.Configuration.GetValue<bool>("Starter:Enabled"))
    await app.Services.GetRequiredService<ReleaseAccounts>().SeedAsync(builder.Configuration);
else
    await app.Services.GetRequiredService<Accounts>().SeedAsync(builder.Configuration);
await app.Services.GetRequiredService<TeachingAccounts>().SeedAsync();
app.MapPost("/api/auth/register", async Task<IResult> (RegisterInput input, Accounts accounts, TeachingAccounts teaching, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var login = input.Login?.Trim().ToLowerInvariant();
    var displayName = input.DisplayName?.Trim();
    if (login is null || login.Length is < 3 or > 32 || !Regex.IsMatch(login, @"\A[a-z0-9][a-z0-9_.-]*\z", RegexOptions.CultureInvariant))
        return Results.BadRequest(new { message = "Логин: 3–32 символа, латинские буквы, цифры, точка, дефис или подчёркивание. Первый символ — буква или цифра." });
    if (login is "admin" or "dispatcher" or "student" || teaching.Reserves(login))
        return Results.Conflict(new { message = "Этот логин недоступен." });
    if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 80 || displayName.Any(char.IsControl))
        return Results.BadRequest(new { message = "Укажите имя длиной до 80 символов." });
    if (input.Password is not { Length: >= 12 and <= 256 } password || string.IsNullOrWhiteSpace(password))
        return Results.BadRequest(new { message = "Пароль должен содержать от 12 до 256 символов." });
    return await accounts.RegisterStudentAsync(login, displayName, password, ct)
        ? Results.StatusCode(StatusCodes.Status201Created)
        : Results.Conflict(new { message = "Этот логин недоступен." });
}).RequireRateLimiting("register");
app.MapPost("/api/auth/login", async Task<IResult> (LoginInput input, Accounts accounts, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (string.IsNullOrWhiteSpace(input.Login) || input.Login.Length > 100 || string.IsNullOrEmpty(input.Password) || input.Password.Length > 256)
        return Results.BadRequest(new { message = "Введите логин и пароль." });
    var result = await accounts.LoginAsync(input.Login.Trim().ToLowerInvariant(), input.Password, ct);
    if (result is null) return Results.Json(new { message = "Неверный логин или пароль." }, statusCode: 401);
    var cookie = BrowserSessionOptions(context);
    cookie.Expires = new DateTimeOffset(DateTime.SpecifyKind(result.User.ExpiresAt, DateTimeKind.Utc));
    context.Response.Cookies.Append(browserSessionCookie, result.Token, cookie);
    return Results.Ok(result);
}).RequireRateLimiting("login");
app.MapGet("/api/auth/session", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var session = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), ct);
    return session is null ? Results.Unauthorized() : Results.Ok(session);
});
// Only restore a browser session on this auth endpoint. Protected APIs still use explicit Bearer authentication.
app.MapGet("/api/auth/resume", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Headers.TryGetValue("Sec-Fetch-Site", out var site) &&
        !string.Equals(site.ToString(), "same-origin", StringComparison.OrdinalIgnoreCase))
        return Results.Unauthorized();
    if (!context.Request.Cookies.TryGetValue(browserSessionCookie, out var token)) return Results.Unauthorized();
    var session = await accounts.GetSessionAsync("Bearer " + token, ct);
    if (session is null)
    {
        context.Response.Cookies.Delete(browserSessionCookie, BrowserSessionOptions(context));
        return Results.Unauthorized();
    }
    return Results.Ok(new LoginResult(token, session));
});
app.MapGet("/api/auth/teaching-scopes", async Task<IResult> (HttpContext context, Accounts accounts, ManagedTeaching teaching, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var user = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), ct);
    if (user is null) return Results.Unauthorized();
    if (user.Role != "teacher") return Results.StatusCode(403);
    return Results.Ok(await teaching.Scopes(user, ct));
});
var admin = app.MapGroup("/api/auth/admin/teachers").AddEndpointFilter(async (invocation, next) =>
{
    var context = invocation.HttpContext;
    context.Response.Headers.CacheControl = "no-store";
    var accounts = context.RequestServices.GetRequiredService<Accounts>();
    var user = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), context.RequestAborted);
    if (user is null) return Results.Unauthorized();
    if (user.Role != "admin") return Results.StatusCode(403);
    return await next(invocation);
});
admin.MapGet("", async (ManagedTeaching teaching, CancellationToken ct) => Results.Ok(await teaching.List(ct)));
admin.MapPost("", async Task<IResult> (CreateTeacherInput input, ManagedTeaching teaching, TeachingAccounts configured, CancellationToken ct) =>
{
    if (!ManagedTeaching.IsLogin(input.Login, out var login))
        return Results.BadRequest(new { message = "Логин: от 3 до 32 латинских букв, цифр или знаков ._-." });
    var name = input.DisplayName?.Trim();
    if (name is not { Length: >= 1 and <= 80 } || name.Any(char.IsControl))
        return Results.BadRequest(new { message = "Укажите имя до 80 символов." });
    if (input.Password is not { Length: >= 12 and <= 256 } password || string.IsNullOrWhiteSpace(password))
        return Results.BadRequest(new { message = "Пароль должен содержать от 12 до 256 символов." });
    var scopes = ManagedTeaching.Validate(input.Scopes);
    if (scopes is null) return InvalidScopes();
    var created = configured.Reserves(login) ? null : await teaching.Create(login,name,password,scopes,ct);
    return created is null ? Results.Conflict(new { message = "Логин уже занят или зарезервирован." })
        : Results.Json(created, statusCode: 201);
});
admin.MapPut("/{id:int}/scopes", async Task<IResult> (int id, PutTeacherScopes input, ManagedTeaching teaching, CancellationToken ct) =>
{
    var scopes = ManagedTeaching.Validate(input.Scopes);
    if (scopes is null) return InvalidScopes();
    return await teaching.Update(id,scopes,ct) ? Results.NoContent() : Results.NotFound();
});
var studentPreferences = app.MapGroup("/api/auth/student-preferences");
studentPreferences.MapGet("", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var user = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), ct);
    if (user is null) return Results.Unauthorized();
    if (user.Role != "student") return Results.StatusCode(403);
    return Results.Ok(new StudentPreferences(await accounts.StudentGroupAsync(user.Id, ct)));
});
studentPreferences.MapPut("", async Task<IResult> (StudentPreferences input, HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var user = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), ct);
    if (user is null) return Results.Unauthorized();
    if (user.Role != "student") return Results.StatusCode(403);
    var group = input.Group?.Trim();
    if (group is { Length: > 150 } || group?.Any(char.IsControl) == true)
        return Results.BadRequest(new { message = "Название группы должно содержать до 150 символов." });
    if (string.IsNullOrEmpty(group)) group = null;
    await accounts.SetStudentGroupAsync(user.Id, group, ct);
    return Results.Ok(new StudentPreferences(group));
});
app.MapPost("/api/auth/logout", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    var token = Accounts.ReadToken(context.Request.Headers.Authorization.ToString());
    if (token is null) return Results.Unauthorized();
    await accounts.LogoutAsync(token, ct);
    if (context.Request.Cookies.TryGetValue(browserSessionCookie, out var browserToken) &&
        string.Equals(token, browserToken, StringComparison.OrdinalIgnoreCase))
        context.Response.Cookies.Delete(browserSessionCookie, BrowserSessionOptions(context));
    return Results.NoContent();
});
app.Run();
static IResult InvalidScopes() => Results.BadRequest(new { message = "Заполните группу и предмет в каждой строке. Максимум 100 назначений." });
static CookieOptions BrowserSessionOptions(HttpContext context) => new()
{
    HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, Path = "/api/auth", IsEssential = true
};
record RegisterInput(string? Login, string? DisplayName, string? Password);
record LoginInput(string? Login, string? Password);
record SessionUser(int Id, string Login, string DisplayName, string Role, DateTime ExpiresAt);
record LoginResult(string Token, SessionUser User);
record StudentPreferences(string? Group);
class Accounts(NpgsqlDataSource source, PasswordHasher<string> hasher)
{
    private readonly string dummyHash = hasher.HashPassword("unknown", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    public async Task SeedAsync(IConfiguration configuration)
    {
        foreach (var (key, login, display, role) in new[] { ("Dispatcher", "dispatcher", "Диспетчер", "dispatcher"), ("Student", "student", "Тестовый студент", "student"), ("Admin", "admin", "Администратор", "admin") })
        {
            var password = configuration[$"Bootstrap:{key}Password"];
            if (string.IsNullOrEmpty(password)) continue;
            if (password.Length < 12 || password.Length > 256) throw new InvalidOperationException("Bootstrap passwords must contain 12–256 characters.");
            await using var cmd = source.CreateCommand("INSERT INTO users(login,display_name,password_hash,role) VALUES ($1,$2,$3,$4) ON CONFLICT(login) DO NOTHING");
            cmd.Parameters.AddWithValue(login); cmd.Parameters.AddWithValue(display);
            cmd.Parameters.AddWithValue(hasher.HashPassword(login, password)); cmd.Parameters.AddWithValue(role);
            await cmd.ExecuteNonQueryAsync();
        }
    }
    public async Task<bool> RegisterStudentAsync(string login, string displayName, string password, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("INSERT INTO users(login,display_name,password_hash,role) VALUES ($1,$2,$3,'student') ON CONFLICT(login) DO NOTHING");
        cmd.Parameters.AddWithValue(login);
        cmd.Parameters.AddWithValue(displayName);
        cmd.Parameters.AddWithValue(hasher.HashPassword(login, password));
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
    public async Task<LoginResult?> LoginAsync(string login, string password, CancellationToken ct)
    {
        int id = 0; string display = "", role = "", hash = dummyHash;
        await using (var cmd = source.CreateCommand("SELECT id,display_name,role,password_hash FROM users WHERE login=$1"))
        {
            cmd.Parameters.AddWithValue(login);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct)) { id=reader.GetInt32(0); display=reader.GetString(1); role=reader.GetString(2); hash=reader.GetString(3); }
        }
        var verified = hasher.VerifyHashedPassword(login, hash, password);
        if (id == 0 || verified == PasswordVerificationResult.Failed) return null;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expires = DateTime.UtcNow.AddHours(1);
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cleanup = new NpgsqlCommand("DELETE FROM sessions WHERE expires_at <= now()", conn, tx)) await cleanup.ExecuteNonQueryAsync(ct);
        if (verified == PasswordVerificationResult.SuccessRehashNeeded)
        {
            await using var rehash = new NpgsqlCommand("UPDATE users SET password_hash=$1 WHERE id=$2", conn, tx);
            rehash.Parameters.AddWithValue(hasher.HashPassword(login,password)); rehash.Parameters.AddWithValue(id);
            await rehash.ExecuteNonQueryAsync(ct);
        }
        await using var insert = new NpgsqlCommand("INSERT INTO sessions(token_hash,user_id,expires_at) VALUES ($1,$2,$3)",conn,tx);
        insert.Parameters.AddWithValue(Hash(token)); insert.Parameters.AddWithValue(id); insert.Parameters.AddWithValue(expires);
        await insert.ExecuteNonQueryAsync(ct); await tx.CommitAsync(ct);
        return new(token, new(id,login,display,role,expires));
    }
    public async Task<SessionUser?> GetSessionAsync(string header, CancellationToken ct)
    {
        var token = ReadToken(header); if(token is null) return null;
        await using var cmd = source.CreateCommand("SELECT u.id,u.login,u.display_name,u.role,s.expires_at FROM sessions s JOIN users u ON u.id=s.user_id WHERE s.token_hash=$1 AND s.expires_at>now()");
        cmd.Parameters.AddWithValue(Hash(token));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetDateTime(4)) : null;
    }
    public async Task<string?> StudentGroupAsync(int userId, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT group_name FROM student_preferences WHERE user_id = $1");
        cmd.Parameters.AddWithValue(userId);
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }
    public async Task SetStudentGroupAsync(int userId, string? group, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand(group is null
            ? "DELETE FROM student_preferences WHERE user_id = $1"
            : "INSERT INTO student_preferences(user_id, group_name) VALUES ($1, $2) ON CONFLICT (user_id) DO UPDATE SET group_name = excluded.group_name");
        cmd.Parameters.AddWithValue(userId);
        if (group is not null) cmd.Parameters.AddWithValue(group);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    public async Task LogoutAsync(string token, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("DELETE FROM sessions WHERE token_hash=$1");
        cmd.Parameters.AddWithValue(Hash(token)); await cmd.ExecuteNonQueryAsync(ct);
    }
    public static string? ReadToken(string header)
    {
        if(!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token=header[7..]; return token.Length==64 && token.All(Uri.IsHexDigit) ? token : null;
    }
    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.ToUpperInvariant())));
}
