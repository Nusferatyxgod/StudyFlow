using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record ResourceUnavailability(string Kind, int ResourceId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, string Reason);
record UnavailabilityChange(int Version, ResourceUnavailability Input);
record UnavailabilityItem(int Id, int Version, ResourceUnavailability Input);

sealed class UnavailabilityStore(NpgsqlDataSource source, CatalogClient catalog)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<IResult> List(CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        return Results.Ok(await Read(connection, null, ct));
    }
    internal static async Task<List<UnavailabilityItem>> Read(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct, DateOnly? date = null)
    {
        await using var cmd = new NpgsqlCommand("SELECT id,version,payload::text FROM resource_unavailability WHERE $1::text IS NULL OR payload->>'date'=$1 ORDER BY payload->>'date',id", connection, tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, date is null ? DBNull.Value : date.Value.ToString("yyyy-MM-dd"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<UnavailabilityItem>();
        while (await reader.ReadAsync(ct)) items.Add(new(reader.GetInt32(0), reader.GetInt32(1), JsonSerializer.Deserialize<ResourceUnavailability>(reader.GetString(2), Json)!));
        return items;
    }
    internal static string? Conflict(LessonInput lesson, IEnumerable<UnavailabilityItem> blocks)
    {
        var block = blocks.FirstOrDefault(x => x.Input.Date == lesson.Date && x.Input.StartsAt < lesson.EndsAt && x.Input.EndsAt > lesson.StartsAt &&
            (x.Input.Kind == "teachers" && x.Input.ResourceId == lesson.TeacherId || x.Input.Kind == "rooms" && x.Input.ResourceId == lesson.RoomId));
        return block is null ? null : $"{(block.Input.Kind == "teachers" ? "Преподаватель" : "Аудитория")} недоступен в указанное время: {block.Input.Reason}.";
    }
    public async Task<IResult> Save(int? id, UnavailabilityChange change, HttpContext http, CancellationToken ct)
    {
        var input = change.Input;
        if (input is null || input.Kind is not ("teachers" or "rooms") || input.ResourceId <= 0 || input.Date.Year is < 2000 or > 2100 ||
            input.StartsAt >= input.EndsAt || input.StartsAt.Second != 0 || input.EndsAt.Second != 0 ||
            input.StartsAt.Ticks % TimeSpan.TicksPerMinute != 0 || input.EndsAt.Ticks % TimeSpan.TicksPerMinute != 0 ||
            string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 300)
            return Results.BadRequest(new { message = "Укажите ресурс, дату, интервал с точностью до минуты и причину недоступности." });
        var data = await catalog.ReadAsync(http, ct);
        if (!data[input.Kind].Any(x => x.Id == input.ResourceId)) return Results.Conflict(new { message = "Ресурс не найден. Обновите справочники." });
        input = input with { Reason = input.Reason.Trim() };
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using var cmd = new NpgsqlCommand(id is null
            ? "INSERT INTO resource_unavailability(payload) VALUES ($1) RETURNING id,version"
            : "UPDATE resource_unavailability SET payload=$1,version=version+1 WHERE id=$2 AND version=$3 RETURNING id,version", connection, tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input, Json));
        if (id is not null) { cmd.Parameters.AddWithValue(id.Value); cmd.Parameters.AddWithValue(change.Version); }
        int savedId, version;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.Conflict(new { message = "Ограничение изменено или удалено. Обновите список." });
            savedId = reader.GetInt32(0); version = reader.GetInt32(1);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new UnavailabilityItem(savedId, version, input));
    }
    public async Task<IResult> Delete(int id, int version, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM resource_unavailability WHERE id=$1 AND version=$2", connection, tx);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(version);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict(new { message = "Ограничение изменено или удалено. Обновите список." });
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
