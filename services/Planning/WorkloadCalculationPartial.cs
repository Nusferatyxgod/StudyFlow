using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record PartialRecalculationInput(int ExpectedVersion, int[]? WorkloadIds);
record PartialRecalculationApply(int ExpectedVersion);
record PartialDraft(Guid Id, DateTime CreatedAt, int Version, int CalendarId, CalculatedLesson[] Lessons, CalculatedLesson[] RemovedLessons);
record PartialRecalculationPlan(Guid PartialDraftId, int ExpectedVersion, string CatalogStamp, WorkloadCalculationSnapshot Snapshot);
record PartialLessonChange(int WorkloadId, int Number, CalculatedLesson Before, CalculatedLesson After);

static class PartialRecalculationRoutes
{
    internal static void MapPartialWorkloadRecalculation(this RouteGroupBuilder routes)
    {
        const string prefix = "/generated-drafts/{id:guid}/partial-recalculation";
        routes.MapPost(prefix + "/preview", (Guid id, PartialRecalculationInput input, WorkloadCalculation service, HttpContext http, CancellationToken ct) =>
            service.PreviewPartial(id, input, http, ct));
        routes.MapPost(prefix + "/{previewId:guid}/apply", (Guid id, Guid previewId, PartialRecalculationApply input, WorkloadCalculation service, HttpContext http, CancellationToken ct) =>
            service.ApplyPartial(id, previewId, input, http, ct));
    }
}

sealed partial class WorkloadCalculation
{
    private static IResult PartialConflict(string message) => Results.Conflict(new { message });
    private static string CatalogStamp(Dictionary<string, CatalogItem[]> data) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(data.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new
        {
            x.Key,
            Items = x.Value.OrderBy(e => e.Id).Select(e => e with
            {
                EquipmentIds = e.EquipmentIds.Order().ToArray(),
                SubjectIds = e.SubjectIds.Order().ToArray(),
                SourceIds = e.SourceIds?.Order(StringComparer.Ordinal).ToArray()
            })
        }), Json)));

    private static async Task<PartialDraft?> ReadPartialDraft(Guid draft, NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT d.created_at,d.version,(c.payload->>'calendarId')::int,d.payload::text,d.removed_payload::text
            FROM generated_drafts d JOIN workload_calculations c ON c.id=d.calculation_id
            WHERE d.id=$1 FOR UPDATE OF d
            """, connection, tx);
        cmd.Parameters.AddWithValue(draft);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return !await r.ReadAsync(ct) ? null : new(draft,r.GetDateTime(0),r.GetInt32(1),r.GetInt32(2),
            JsonSerializer.Deserialize<CalculatedLesson[]>(r.GetString(3), Json)!,
            JsonSerializer.Deserialize<CalculatedLesson[]>(r.GetString(4), Json)!);
    }

    private static bool TryPreserveNumbers(CalculatedLesson[] before, CalculatedLesson[] result,
        out CalculatedLesson[] normalized, out PartialLessonChange[] changes)
    {
        normalized = []; changes = [];
        var replacements = result.ToLookup(x => x.WorkloadId);
        if (result.Length != before.Length ||
            before.GroupBy(x => x.WorkloadId).Any(g => replacements[g.Key].Count() != g.Count()))
            return false;
        var mapped = new List<CalculatedLesson>(before.Length);
        var differences = new List<PartialLessonChange>();
        foreach (var group in before.GroupBy(x => x.WorkloadId))
        {
            var old = group.OrderBy(x => x.Number).ToArray();
            var candidates = replacements[group.Key].ToList();
            // Keep existing keys on unchanged placements, then pair only remaining rows.
            var assignments = new CalculatedLesson?[old.Length];
            for (var i = 0; i < old.Length; i++)
            {
                var index = candidates.FindIndex(x => SamePlacement(old[i], x));
                if (index >= 0) { assignments[i] = candidates[index]; candidates.RemoveAt(index); }
            }
            var other = candidates.OrderBy(x => x.Date).ThenBy(x => x.StartsAt).ThenBy(x => x.Number).GetEnumerator();
            for (var i = 0; i < old.Length; i++)
            {
                var chosen = assignments[i];
                if (chosen is null) { other.MoveNext(); chosen = other.Current; }
                var replacement = chosen with { Number = old[i].Number };
                // On an unchanged placement preserve existing warnings/annotations verbatim.
                if (SamePlacement(old[i], replacement)) replacement = old[i];
                else differences.Add(new(group.Key, old[i].Number, old[i], replacement));
                mapped.Add(replacement);
            }
        }
        normalized = mapped.ToArray(); changes = differences.ToArray(); return true;
    }

    private static bool SamePlacement(CalculatedLesson a, CalculatedLesson b) =>
        a.SubjectId == b.SubjectId && a.Kind == b.Kind && a.Date == b.Date && a.StartsAt == b.StartsAt && a.EndsAt == b.EndsAt &&
        a.TeacherId == b.TeacherId && a.RoomId == b.RoomId && a.CapacityUnchecked == b.CapacityUnchecked && a.ComputerRoomFallback == b.ComputerRoomFallback &&
        a.WeekLabel == b.WeekLabel && a.Participants.SequenceEqual(b.Participants) && a.EquipmentIds.SequenceEqual(b.EquipmentIds);

    public async Task<IResult> PreviewPartial(Guid draftId, PartialRecalculationInput request, HttpContext http, CancellationToken ct)
    {
        if (request.ExpectedVersion < 1 || request.WorkloadIds is not { Length: >= 1 and <= 50 } ids ||
            ids.Any(x => x < 1) || ids.Distinct().Count() != ids.Length)
            return Results.BadRequest(new { message = "Выберите от 1 до 50 разных нагрузок из черновика." });
        PreparedCalculation prepared;
        CalculatedLesson[] before;
        await using (var connection = await source.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await PlanningStore.Lock(connection, tx, ct);
            var draft = await ReadPartialDraft(draftId, connection, tx, ct);
            if (draft is null) return Results.NotFound();
            if (draft.Version != request.ExpectedVersion) return PartialConflict("Черновик уже изменился. Обновите его перед пересчётом.");
            var selected = ids.ToHashSet();
            before = draft.Lessons.Where(x => selected.Contains(x.WorkloadId)).ToArray();
            if (before.Select(x => x.WorkloadId).Distinct().Count() != ids.Length)
                return Results.BadRequest(new { message = "В выбранном черновике не у всех указанных нагрузок есть активные занятия." });
            if (draft.RemovedLessons.Any(x => selected.Contains(x.WorkloadId)))
                return PartialConflict("У выбранной нагрузки есть удалённые вручную пары. Частичный пересчёт не восстанавливает их; снимите выбор с этой нагрузки.");
            var data = await catalog.ReadAsync(http, ct);
            // Keep the remaining draft fixed and search the original workload constraints.
            var (proposalInput, error) = await CaptureLocked(new(draft.CalendarId, ids), data, connection, tx, ct, partial: draft);
            if (error is not null) return error;
            prepared = proposalInput!;
            await tx.CommitAsync(ct);
        }

        var previewId = Guid.NewGuid();
        var proposal = Calculate(prepared, previewId, ct, includeWeekCoverage: false).Snapshot;
        var warnings = proposal.Warnings.ToList();
        var canApply = false;
        PartialLessonChange[] changes = [];
        if (proposal.Unplaced.Length > 0 || !TryPreserveNumbers(before, proposal.Placed, out var replacements, out changes))
            warnings.Add("Новый вариант не заменяет все выбранные пары один к одному. Черновик останется без изменений.");
        else if (changes.Length == 0)
            warnings.Add("Выбранные пары остались на тех же местах. Сохранять нечего.");
        else if (proposal.Placed.Any(x => x.CapacityUnchecked))
            warnings.Add("Для части пар не подтверждена вместимость. Черновик останется без изменений.");
        else
        {
            canApply = true;
            var plan = new PartialRecalculationPlan(draftId, request.ExpectedVersion, CatalogStamp(prepared.Data),
                proposal with { Placed = replacements });
            await using var connection = await source.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO workload_calculations(id,payload) VALUES ($1,$2)
                """, connection);
            cmd.Parameters.AddWithValue(previewId);
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(plan, Json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return Results.Ok(new { id = canApply ? (Guid?)previewId : null, beforeCount = before.Length,
            afterCount = proposal.Placed.Length, changes, failed = proposal.Unplaced, warnings, canApply });
    }

    public async Task<IResult> ApplyPartial(Guid draftId, Guid previewId, PartialRecalculationApply request, HttpContext http, CancellationToken ct)
    {
        if (request.ExpectedVersion < 1) return Results.BadRequest(new { message = "Укажите версию черновика." });
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        var draft = await ReadPartialDraft(draftId, connection, tx, ct);
        if (draft is null) return Results.NotFound();
        if (draft.Version != request.ExpectedVersion)
            return PartialConflict("Черновик изменился после предпросмотра. Пересчитайте заново.");
        PartialRecalculationPlan plan;
        await using (var cmd = new NpgsqlCommand("""
            SELECT payload::text,applied,created_at > now() - interval '30 minutes'
            FROM workload_calculations WHERE id=$1 AND payload->>'partialDraftId'=$2 FOR UPDATE
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue(previewId); cmd.Parameters.AddWithValue(draftId.ToString());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return Results.NotFound();
            if (r.GetBoolean(1) || !r.GetBoolean(2))
                return PartialConflict("Предпросмотр уже применён или устарел. Пересчитайте заново.");
            plan = JsonSerializer.Deserialize<PartialRecalculationPlan>(r.GetString(0), Json)!;
        }
        if (plan.ExpectedVersion != draft.Version) return PartialConflict("Версия черновика изменилась. Пересчитайте заново.");
        var preview = plan.Snapshot;
        var ids = preview.WorkloadVersions.Select(x => x.Id).ToArray();
        var data = await catalog.ReadAsync(http, ct);
        if (CatalogStamp(data) != plan.CatalogStamp) return PartialConflict("Справочники изменились. Пересчитайте заново.");
        var (prepared, error) = await CaptureLocked(new(draft.CalendarId, ids), data, connection, tx, ct, partial: draft);
        if (error is not null) return error;
        if (prepared!.Calendar.Id != preview.CalendarId || prepared.Calendar.Version != preview.CalendarVersion ||
            !prepared.Workloads.Select(x => new WorkloadVersion(x.Id, x.Version)).SequenceEqual(preview.WorkloadVersions) ||
            preview.AssignedCounts is null || ids.Any(id => prepared.Assigned.GetValueOrDefault(id) != preview.AssignedCounts[id]))
            return PartialConflict("Календарь, нагрузка или число уже размещённых пар изменилось. Пересчитайте заново.");
        var selected = ids.ToHashSet();
        var originalKeys = draft.Lessons.Where(x => selected.Contains(x.WorkloadId)).Select(x => (x.WorkloadId, x.Number)).ToHashSet();
        if (draft.RemovedLessons.Any(x => selected.Contains(x.WorkloadId)) || preview.Unplaced.Length != 0 ||
            preview.Placed.Length != originalKeys.Count || preview.Placed.Any(x => x.CapacityUnchecked) ||
            !originalKeys.SetEquals(preview.Placed.Select(x => (x.WorkloadId,x.Number))))
            return PartialConflict("Предпросмотр не заменяет все выбранные занятия. Черновик не изменён.");

        var index = new OccupancyIndex(prepared.Occupied);
        var blocks = prepared.Blocks.ToLookup(x => (x.Input.Kind, x.Input.ResourceId));
        var weeks = prepared.Weeks.ToDictionary(x => (x.WorkloadId,x.Week), x => x.Count);
        var work = prepared.Workloads.ToDictionary(x => x.Id, x => x.Input);
        var warnings = new HashSet<string>();
        var ordinal = 0;
        long comparisons = 0;
        foreach (var lesson in preview.Placed)
        {
            var key = (lesson.WorkloadId, WeekStart(lesson.Date));
            weeks[key] = weeks.GetValueOrDefault(key) + 1;
            if (work[lesson.WorkloadId].WeeklyLimit(key.Item2) is {} max && weeks[key] > max)
                return PartialConflict("Недельное распределение изменилось. Пересчитайте заново.");
            var input = new StudyFlow.Shared.LessonInput(lesson.Participants[0].GroupId, lesson.TeacherId, lesson.SubjectId, lesson.RoomId,
                lesson.Date, lesson.StartsAt, lesson.EndsAt, lesson.EquipmentIds);
            var relevant = blocks[("teachers",lesson.TeacherId)].Concat(blocks[("rooms",lesson.RoomId)])
                .Concat(lesson.Participants.Select(x => x.GroupId).Distinct().SelectMany(id => blocks[("groups",id)])).ToArray();
            var candidate = ToOccupancy("частичный пересчёт", ++ordinal, lesson);
            var neighbours = index.Neighbours(candidate);
            comparisons += neighbours.Length + relevant.Length;
            if (comparisons > 5_000_000) return PartialConflict("Слишком много проверок занятости. Сократите число выбранных нагрузок.");
            if (UnavailabilityStore.Conflict(input, relevant, lesson.Participants) is {} unavailable)
                return PartialConflict($"Нагрузка №{lesson.WorkloadId}: {unavailable}");
            var result = ScheduleOccupancy.Validate(candidate, null, neighbours);
            if (result.Error is {} conflict) return PartialConflict($"Нагрузка №{lesson.WorkloadId}: {conflict}");
            warnings.UnionWith(result.Warnings);
            index.Add(candidate);
        }
        // Re-read independent Catalog after validating the locked Planning state.
        if (CatalogStamp(await catalog.ReadAsync(http, ct)) != plan.CatalogStamp)
            return PartialConflict("Справочники изменились при проверке. Пересчитайте заново.");
        var replacements = preview.Placed.ToDictionary(x => (x.WorkloadId, x.Number));
        var lessons = draft.Lessons.Select(x => replacements.GetValueOrDefault((x.WorkloadId, x.Number), x)).ToArray();
        await using (var cmd = new NpgsqlCommand("UPDATE generated_drafts SET payload=$1,version=version+1 WHERE id=$2 AND version=$3", connection, tx))
        {
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(lessons, Json));
            cmd.Parameters.AddWithValue(draftId); cmd.Parameters.AddWithValue(draft.Version);
            if (await cmd.ExecuteNonQueryAsync(ct) != 1) return PartialConflict("Черновик изменился. Пересчитайте заново.");
        }
        await using (var cmd = new NpgsqlCommand("UPDATE workload_calculations SET applied=true WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(previewId); await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { draft.Id, draft.CreatedAt, lessons, version = draft.Version + 1, draft.RemovedLessons, draft.CalendarId, warnings });
    }
}
