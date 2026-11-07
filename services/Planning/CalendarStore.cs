using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record CalendarSlot(int Weekday, TimeOnly StartsAt, TimeOnly EndsAt);
record CalendarInput(string Name, DateOnly From, DateOnly To, CalendarSlot[] Slots, DateOnly[] ExcludedDates);
record CalendarChange(int Version, CalendarInput Input);
record CalendarItem(int Id, int Version, CalendarInput Input);

sealed class CalendarStore(NpgsqlDataSource source)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<IResult> List(CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT id,version,payload::text FROM planning_calendars ORDER BY id");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<CalendarItem>();
        while (await reader.ReadAsync(ct)) items.Add(new(reader.GetInt32(0), reader.GetInt32(1), JsonSerializer.Deserialize<CalendarInput>(reader.GetString(2), Json)!));
        return Results.Ok(items);
    }
    public async Task<IResult> Save(int? id, CalendarChange change, CancellationToken ct)
    {
        var input = change.Input;
        if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 150 ||
            input.From.Year is < 2000 or > 2100 || input.To.Year is < 2000 or > 2100 || input.From > input.To || input.To.DayNumber - input.From.DayNumber > 730 ||
            input.Slots is null || input.Slots.Length is < 1 or > 140 || input.Slots.Any(s => s is null || s.Weekday is < 1 or > 7 ||
                s.StartsAt >= s.EndsAt || s.StartsAt.Second != 0 || s.EndsAt.Second != 0 || s.StartsAt.Ticks % TimeSpan.TicksPerMinute != 0 || s.EndsAt.Ticks % TimeSpan.TicksPerMinute != 0) ||
            input.ExcludedDates is null || input.ExcludedDates.Length > 731 || input.ExcludedDates.Distinct().Count() != input.ExcludedDates.Length ||
            input.ExcludedDates.Any(d => d < input.From || d > input.To))
            return Results.BadRequest(new { message = "Проверьте название, период до двух лет, интервалы дней недели и исключённые даты внутри периода." });
        if (input.Slots.GroupBy(s => s.Weekday).Any(day => day.OrderBy(s => s.StartsAt).Zip(day.OrderBy(s => s.StartsAt).Skip(1), (a, b) => a.EndsAt > b.StartsAt).Any(overlap => overlap)))
            return Results.BadRequest(new { message = "Интервалы одного дня недели не должны пересекаться." });
        input = input with { Name = input.Name.Trim(), Slots = input.Slots.OrderBy(s => s.Weekday).ThenBy(s => s.StartsAt).ToArray(), ExcludedDates = input.ExcludedDates.Order().ToArray() };
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using var cmd = new NpgsqlCommand(id is null
            ? "INSERT INTO planning_calendars(payload) VALUES ($1) RETURNING id,version"
            : "UPDATE planning_calendars SET payload=$1,version=version+1 WHERE id=$2 AND version=$3 RETURNING id,version", connection, tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input, Json));
        if (id is not null) { cmd.Parameters.AddWithValue(id.Value); cmd.Parameters.AddWithValue(change.Version); }
        int savedId, version;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.Conflict(new { message = "Календарь изменён или удалён. Обновите список." });
            savedId = reader.GetInt32(0); version = reader.GetInt32(1);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new CalendarItem(savedId, version, input));
    }
    public async Task<IResult> Delete(int id, int version, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using var cmd = new NpgsqlCommand("DELETE FROM planning_calendars WHERE id=$1 AND version=$2", connection, tx);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(version);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict(new { message = "Календарь изменён или удалён. Обновите список." });
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
