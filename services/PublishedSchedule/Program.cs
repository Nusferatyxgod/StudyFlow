using Npgsql;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
var connectionString = builder.Configuration.GetConnectionString("Database")
    ?? throw new InvalidOperationException("ConnectionStrings__Database is required.");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));
var app = builder.Build();
app.UseExceptionHandler();
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/ready", async (NpgsqlDataSource source, CancellationToken ct) =>
{
    try
    {
        await using var command = source.CreateCommand("SELECT 1");
        await command.ExecuteScalarAsync(ct);
        return Results.Ok(new { status = "ready" });
    }
    catch (NpgsqlException)
    {
        return Results.StatusCode(503);
    }
});
app.MapGet("/api/public/groups", async (NpgsqlDataSource source, CancellationToken ct) =>
{
    await using var command = source.CreateCommand("SELECT DISTINCT group_name FROM published_lessons ORDER BY group_name");
    await using var reader = await command.ExecuteReaderAsync(ct);
    var groups = new List<string>();
    while (await reader.ReadAsync(ct)) groups.Add(reader.GetString(0));
    return Results.Ok(groups);
});
app.MapGet("/api/public/schedule", async (string group, NpgsqlDataSource source, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(group) || group.Length > 100) return Results.BadRequest();
    await using var command = source.CreateCommand("SELECT id, group_name, day_label, starts_at, ends_at, subject, teacher, room FROM published_lessons WHERE group_name = $1 ORDER BY day_order, starts_at");
    command.Parameters.AddWithValue(group);
    await using var reader = await command.ExecuteReaderAsync(ct);
    var lessons = new List<Lesson>();
    while (await reader.ReadAsync(ct))
        lessons.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
    return Results.Ok(lessons);
});
app.Run();
record Lesson(int Id, string Group, string Day, string StartsAt, string EndsAt, string Subject, string Teacher, string Room);
