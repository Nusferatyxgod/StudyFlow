using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record WorkloadParticipant(int GroupId, int Subgroup);
record WorkloadOrigin(string SourceUrl, string SourceSha256, string SourceRowId, string SourceValuesJson, string SourceCellsJson,
    string HourField, string SourceHours, int SuggestedPairs, string? SourceGroupName = null, string? SourceGroupId = null, string? SourceAcademicYear = null,
    string? SourceKind = null);
record WorkloadWeekTarget(DateOnly WeekStart, int LessonCount);
record WorkloadInput(string Kind, int SubjectId, WorkloadParticipant[] Participants, int[] TeacherIds,
    DateOnly From, DateOnly To, int LessonCount, int DurationMinutes, int[] EquipmentIds, int? MaxPerWeek = null, string[]? WeekLabels = null,
    WorkloadOrigin? Origin = null, WorkloadWeekTarget[]? WeekTargets = null)
{
    internal bool HasWeeklyLimit => MaxPerWeek is not null || WeekTargets is not null;

    internal int? WeeklyLimit(DateOnly weekStart) =>
        WeekTargets is null ? MaxPerWeek : WeekTargets.FirstOrDefault(target => target.WeekStart == weekStart)?.LessonCount ?? 0;
}
record WorkloadChange(int Version, WorkloadInput Input);
record WorkloadItem(int Id, int Version, WorkloadInput Input);

sealed class WorkloadStore(NpgsqlDataSource source, CatalogClient catalog)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<IResult> List(CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            WITH assigned AS (
                SELECT (lesson->>'workloadId')::int AS workload_id, count(*)::int AS amount
                FROM generated_drafts d, jsonb_array_elements(d.payload) lesson
                GROUP BY (lesson->>'workloadId')::int
            )
            SELECT w.id,w.version,w.payload::text,COALESCE(a.amount,0)
            FROM planning_workload w LEFT JOIN assigned a ON a.workload_id=w.id ORDER BY w.id
            """);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<object>();
        while (await reader.ReadAsync(ct)) items.Add(new { id = reader.GetInt32(0), version = reader.GetInt32(1), input = JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(2), Json)!, assignedCount = reader.GetInt32(3) });
        return Results.Ok(items);
    }
    public async Task<IResult> Save(int? id, WorkloadChange change, HttpContext http, CancellationToken ct)
    {
        var input = change.Input;
        if (input is null || string.IsNullOrWhiteSpace(input.Kind) || input.Kind.Trim().Length > 100 ||
            input.From.Year is < 2000 or > 2100 || input.To.Year is < 2000 or > 2100 || input.From > input.To ||
            input.LessonCount is < 1 or > 1000 || input.DurationMinutes is < 1 or > 720 || input.MaxPerWeek is < 1 or > 50 ||
            input.WeekLabels is { Length: > 20 } || input.WeekLabels is {} weekLabels && (weekLabels.Any(x => string.IsNullOrWhiteSpace(x) || x.Trim().Length > 100) || weekLabels.Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != weekLabels.Length) ||
            input.Participants is null || input.Participants.Length is < 1 or > 100 || input.Participants.Any(p => p is null || p.GroupId <= 0 || p.Subgroup < 0 || p.Subgroup > 100) ||
            input.Participants.Select(p => (p.GroupId, p.Subgroup)).Distinct().Count() != input.Participants.Length ||
            input.TeacherIds is null || input.TeacherIds.Length > 100 || input.TeacherIds.Any(x => x <= 0) || input.TeacherIds.Distinct().Count() != input.TeacherIds.Length ||
            input.EquipmentIds is null || input.EquipmentIds.Length > 100 || input.EquipmentIds.Any(x => x <= 0) || input.EquipmentIds.Distinct().Count() != input.EquipmentIds.Length ||
            input.Origin is {} origin && (string.IsNullOrWhiteSpace(origin.SourceUrl) || origin.SourceUrl.Length > 1000 ||
                origin.SourceSha256 is null || origin.SourceSha256.Length != 64 || origin.SourceSha256.Any(c => !Uri.IsHexDigit(c)) ||
                string.IsNullOrWhiteSpace(origin.SourceRowId) || origin.SourceRowId.Length > 200 ||
                string.IsNullOrWhiteSpace(origin.SourceValuesJson) || origin.SourceValuesJson.Length > 20000 ||
                string.IsNullOrWhiteSpace(origin.SourceCellsJson) || origin.SourceCellsJson.Length > (origin.SourceKind == "observed_schedule" ? 500000 : 30000) ||
                (origin.SourceKind is null && origin.HourField is not ("lecture_hours" or "lesson_hours" or "practice_hours" or "lab_hours")) ||
                (origin.SourceKind is not null && (origin.SourceKind != "observed_schedule" || origin.HourField != "observed_pairs")) ||
                string.IsNullOrWhiteSpace(origin.SourceHours) || origin.SourceHours.Length > 32 || origin.SuggestedPairs is < 1 or > 1000 ||
                origin.SourceGroupName is { Length: > 200 } || origin.SourceGroupId is { Length: > 100 } || origin.SourceAcademicYear is { Length: > 100 }) ||
            input.Participants.GroupBy(p => p.GroupId).Any(g => g.Count() > 1 && g.Any(p => p.Subgroup == 0)))
            return Results.BadRequest(new { message = "Проверьте вид занятия, период, объём, длительность, участников и выбранные ресурсы." });
        if (input.WeekTargets is { } targets &&
            (targets.Length is < 1 or > 110 ||
             targets.Any(target => target is null || target.WeekStart.DayOfWeek != DayOfWeek.Monday ||
                 target.WeekStart < WorkloadCalculation.WeekStart(input.From) || target.WeekStart > input.To ||
                 target.LessonCount is < 1 or > 1000 || target.LessonCount > input.MaxPerWeek) ||
             targets.Select(target => target.WeekStart).Distinct().Count() != targets.Length ||
             targets.Sum(target => target.LessonCount) != input.LessonCount))
            return Results.BadRequest(new { message = "Укажите уникальные понедельники внутри периода. Сумма пар по неделям должна совпадать с объёмом нагрузки, а число пар каждой недели — укладываться в её максимум, если он указан." });
        var data = await catalog.ReadAsync(http, ct);
        if (!data["subjects"].Any(x => x.Id == input.SubjectId) || input.Participants.Any(p => !data["groups"].Any(g => g.Id == p.GroupId)) ||
            input.TeacherIds.Any(t => !data["teachers"].Any(x => x.Id == t && x.SubjectIds.Contains(input.SubjectId))) ||
            input.EquipmentIds.Any(e => !data["equipment"].Any(x => x.Id == e)))
            return Results.Conflict(new { message = "Запись справочника не найдена или преподаватель не закреплён за дисциплиной. Обновите справочники." });
        input = input with { Kind = input.Kind.Trim(), TeacherIds = input.TeacherIds.Order().ToArray(), EquipmentIds = input.EquipmentIds.Order().ToArray(), WeekLabels = input.WeekLabels?.Select(x => x.Trim()).Order(StringComparer.OrdinalIgnoreCase).ToArray() };
        input = input with { WeekTargets = input.WeekTargets?.OrderBy(target => target.WeekStart).ToArray() };
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using var cmd = new NpgsqlCommand(id is null
            ? "INSERT INTO planning_workload(payload) VALUES ($1) RETURNING id,version"
            : "UPDATE planning_workload SET payload=$1,version=version+1 WHERE id=$2 AND version=$3 RETURNING id,version", connection, tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input, Json));
        if (id is not null) { cmd.Parameters.AddWithValue(id.Value); cmd.Parameters.AddWithValue(change.Version); }
        int savedId, version;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.Conflict(new { message = "Нагрузка изменена или удалена другим пользователем. Обновите список." });
            savedId = reader.GetInt32(0); version = reader.GetInt32(1);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new WorkloadItem(savedId, version, input));
    }
    public async Task<IResult> Delete(int id, int version, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await using (var references = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM generated_drafts d, jsonb_array_elements(d.payload || d.removed_payload) lesson WHERE (lesson->>'workloadId')::int=$1)", connection, tx))
        {
            references.Parameters.AddWithValue(id);
            if ((bool)(await references.ExecuteScalarAsync(ct))!)
                return Results.Conflict(new { message = "Эта нагрузка используется в рассчитанном черновике, включая удалённые пары. Сначала удалите связанный черновик; опубликованные пары предварительно снимите с публикации." });
        }
        await using var cmd = new NpgsqlCommand("DELETE FROM planning_workload WHERE id=$1 AND version=$2", connection, tx);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(version);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict(new { message = "Нагрузка изменена или удалена другим пользователем. Обновите список." });
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
