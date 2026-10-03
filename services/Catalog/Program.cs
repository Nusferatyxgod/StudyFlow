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
app.MapGet("/api/catalog/rooms", async (NpgsqlDataSource source, CancellationToken ct) =>
{
    await using var command = source.CreateCommand("SELECT id, name, capacity, room_type FROM rooms ORDER BY name");
    await using var reader = await command.ExecuteReaderAsync(ct);
    var rooms = new List<Room>();
    while (await reader.ReadAsync(ct))
        rooms.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3)));
    return Results.Ok(rooms);
});
app.Run();
record Room(int Id, string Name, int Capacity, string RoomType);
