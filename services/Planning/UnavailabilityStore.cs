using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record ResourceUnavailability(string Kind, int ResourceId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, string Reason, DateOnly? Until = null, int[]? Weekdays = null, DateOnly[]? ExcludedDates = null, int Subgroup = 0);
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
    public async Task<IResult> Find(int id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT id,version,payload::text FROM resource_unavailability WHERE id=$1");
        cmd.Parameters.AddWithValue(id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Results.Ok(ReadRow(reader))
            : Results.NotFound(new { message = "Ограничение удалено или не найдено. Запустите новый расчёт." });
    }

    private static UnavailabilityItem ReadRow(NpgsqlDataReader reader) =>
        new(reader.GetInt32(0), reader.GetInt32(1), JsonSerializer.Deserialize<ResourceUnavailability>(reader.GetString(2), Json)!);

    internal static async Task<List<UnavailabilityItem>> Read(NpgsqlConnection connection, NpgsqlTransaction? tx, CancellationToken ct, DateOnly? date = null)
    {
        await using var cmd = new NpgsqlCommand("SELECT id,version,payload::text FROM resource_unavailability WHERE $1::text IS NULL OR (payload->>'date'<=$1 AND COALESCE(payload->>'until',payload->>'date')>=$1) ORDER BY payload->>'date',id", connection, tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, date is null ? DBNull.Value : date.Value.ToString("yyyy-MM-dd"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<UnavailabilityItem>();
        while (await reader.ReadAsync(ct)) items.Add(ReadRow(reader));
        return items;
    }
    internal static string? Conflict(LessonInput lesson, IEnumerable<UnavailabilityItem> blocks, WorkloadParticipant[]? participants = null) =>
        BlockingItem(lesson, blocks, participants) is { } block ? Describe(block) : null;

    internal static UnavailabilityItem? BlockingItem(LessonInput lesson, IEnumerable<UnavailabilityItem> blocks, WorkloadParticipant[]? participants = null)
    {
        var weekday = lesson.Date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)lesson.Date.DayOfWeek;
        participants ??= [new(lesson.GroupId, 0)];
        return blocks.FirstOrDefault(x => x.Input.Date <= lesson.Date && (x.Input.Until ?? x.Input.Date) >= lesson.Date &&
            (x.Input.Until is null || (x.Input.Weekdays ?? []).Contains(weekday)) && !(x.Input.ExcludedDates ?? []).Contains(lesson.Date) && x.Input.StartsAt < lesson.EndsAt && x.Input.EndsAt > lesson.StartsAt &&
            (x.Input.Kind == "teachers" && x.Input.ResourceId == lesson.TeacherId || x.Input.Kind == "rooms" && x.Input.ResourceId == lesson.RoomId ||
             x.Input.Kind == "groups" && participants.Any(p => p.GroupId == x.Input.ResourceId && (p.Subgroup == 0 || x.Input.Subgroup == 0 || p.Subgroup == x.Input.Subgroup))));
    }

    internal static string Describe(UnavailabilityItem block) =>
        $"{(block.Input.Kind == "teachers" ? "Преподаватель недоступен" : block.Input.Kind == "rooms" ? "Аудитория недоступна" : "Группа или подгруппа недоступна")} в указанное время: {block.Input.Reason}.";

    public async Task<IResult> Save(int? id, UnavailabilityChange change, HttpContext http, CancellationToken ct)
    {
        var input = change.Input;
        if (input is null || input.Kind is not ("teachers" or "rooms" or "groups") || input.ResourceId <= 0 || input.Date.Year is < 2000 or > 2100 ||
            input.Subgroup is < 0 or > 100 || input.Kind != "groups" && input.Subgroup != 0 ||
            input.StartsAt >= input.EndsAt || input.StartsAt.Second != 0 || input.EndsAt.Second != 0 ||
            input.StartsAt.Ticks % TimeSpan.TicksPerMinute != 0 || input.EndsAt.Ticks % TimeSpan.TicksPerMinute != 0 ||
            input.Until is {} until && (until.Year is < 2000 or > 2100 || until < input.Date || until.DayNumber - input.Date.DayNumber > 730 || input.Weekdays is null || input.Weekdays.Length is < 1 or > 7 || input.Weekdays.Any(d => d is < 1 or > 7) || input.Weekdays.Distinct().Count() != input.Weekdays.Length) ||
            input.Until is null && input.Weekdays is { Length: > 0 } ||
            input.ExcludedDates is { Length: > 731 } || input.ExcludedDates is { } excluded && (input.Until is null && excluded.Length > 0 || excluded.Distinct().Count() != excluded.Length || excluded.Any(d => d < input.Date || input.Until is {} last && d > last)) ||
            string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length > 300)
            return Results.BadRequest(new { message = "Укажите ресурс, дату, интервал с точностью до минуты, причину и корректные дни повторения." });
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
