using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using StudyFlow.Shared;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<PasswordHasher<string>>();
builder.Services.AddSingleton<Accounts>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
var app = builder.Build();
app.UseExceptionHandler();
app.UseRateLimiter();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(Accounts).Assembly);
await app.Services.GetRequiredService<Accounts>().SeedAsync(builder.Configuration);
app.MapPost("/api/auth/login", async Task<IResult> (LoginInput input, Accounts accounts, HttpContext context, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (string.IsNullOrWhiteSpace(input.Login) || input.Login.Length > 100 || string.IsNullOrEmpty(input.Password) || input.Password.Length > 256)
        return Results.BadRequest(new { message = "Введите логин и пароль." });
    var result = await accounts.LoginAsync(input.Login.Trim().ToLowerInvariant(), input.Password, ct);
    return result is null ? Results.Json(new { message = "Неверный логин или пароль." }, statusCode: 401) : Results.Ok(result);
}).RequireRateLimiting("login");
app.MapGet("/api/auth/session", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var session = await accounts.GetSessionAsync(context.Request.Headers.Authorization.ToString(), ct);
    return session is null ? Results.Unauthorized() : Results.Ok(session);
});
app.MapPost("/api/auth/logout", async Task<IResult> (HttpContext context, Accounts accounts, CancellationToken ct) =>
{
    var token = Accounts.ReadToken(context.Request.Headers.Authorization.ToString());
    if (token is null) return Results.Unauthorized();
    await accounts.LogoutAsync(token, ct);
    return Results.NoContent();
});
app.Run();
record LoginInput(string? Login, string? Password);
record SessionUser(int Id, string Login, string DisplayName, string Role, DateTime ExpiresAt);
record LoginResult(string Token, SessionUser User);
class Accounts(NpgsqlDataSource source, PasswordHasher<string> hasher)
{
    private readonly string dummyHash = hasher.HashPassword("unknown", Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    public async Task SeedAsync(IConfiguration configuration)
    {
        foreach (var (key, login, display, role) in new[] { ("Dispatcher", "dispatcher", "Диспетчер", "dispatcher"), ("Student", "student", "Тестовый студент", "student") })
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
