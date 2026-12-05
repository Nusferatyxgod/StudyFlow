using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record GeneratedLessonKey(int WorkloadId, int Number);
record GeneratedPublicationSelection(GeneratedLessonKey[] Lessons);
record GeneratedPublicationException(int WorkloadId, int Number, string Subject, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, string[] Reasons);
record GeneratedPublicationExceptions(GeneratedLessonKey[] Lessons);
record GeneratedComputerReserveApproval(int ExpectedCount);
record GeneratedPublicationPlan(Guid Id, Guid DraftId, int DraftVersion, long BaseRevision, ScheduleSnapshot Snapshot, int Added, int Updated, int Removed, GeneratedLessonKey[]? Selection = null, GeneratedPublicationException[]? ApprovedExceptions = null, int PreservedLiveEdits = 0);
sealed class GeneratedPublisher(NpgsqlDataSource source, CatalogClient catalog, PublishedClient published, OccupancyReader occupancy, PlanningStore planning)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string? Validate(CalculatedLesson lesson, Dictionary<string, CatalogItem[]> data)
    {
        var teacher = data["teachers"].FirstOrDefault(t => t.Id == lesson.TeacherId);
        var room = data["rooms"].FirstOrDefault(r => r.Id == lesson.RoomId);
        var groups = lesson.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
        if (!data["subjects"].Any(s => s.Id == lesson.SubjectId) || teacher is null || !teacher.SubjectIds.Contains(lesson.SubjectId) || room is null ||
            groups.Any(g => g?.StudentCount is null) || room.Capacity is null || groups.DistinctBy(g => g!.Id).Sum(g => g!.StudentCount!.Value) > room.Capacity ||
            lesson.EquipmentIds.Any(e => !data["equipment"].Any(x => x.Id == e)) || !ComputerRoomFallback.HasAll(room, lesson.EquipmentIds) && (!lesson.ComputerRoomFallback || !ComputerRoomFallback.Allows(room, lesson.EquipmentIds, data["equipment"])))
            return $"Справочники изменились для нагрузки №{lesson.WorkloadId}; исправьте данные и выполните новый расчёт.";
        return null;
    }
    private static GeneratedLessonKey Key(CalculatedLesson lesson) => new(lesson.WorkloadId, lesson.Number);
    private static bool CanApprove(CalculatedLesson lesson) => lesson.ComputerRoomFallback || lesson.ManualMoveWarnings is { Length: > 0 };
    // Bulk approval applies only to the PC waiver, never removals or manual warnings.
    private static int ComputerReserveApprovalCount(CalculatedLesson[] lessons, CalculatedLesson[] removed) =>
        removed.Length != 0 || lessons.Any(l => l.ManualMoveWarnings is { Length: > 0 })
            ? 0 : lessons.Count(l => l.ComputerRoomFallback);
    private static GeneratedPublicationException Describe(CalculatedLesson lesson, Dictionary<string, CatalogItem[]> data) =>
        new(lesson.WorkloadId, lesson.Number, data["subjects"].Single(s => s.Id == lesson.SubjectId).Name,
            lesson.Date, lesson.StartsAt, lesson.EndsAt, (lesson.ManualMoveWarnings ?? []).Concat(lesson.ComputerRoomFallback ? [ComputerRoomFallback.Warning] : Array.Empty<string>()).ToArray());
    private static GeneratedPublicationPlan Build(Guid draftId, int draftVersion, CalculatedLesson[] lessons, CalculatedLesson[] removed, ScheduleSnapshot current, Dictionary<string, CatalogItem[]> data, GeneratedLessonKey[]? selection = null)
    {
        var protectedKeys = (current.ProtectedOrigins ?? []).ToHashSet(StringComparer.Ordinal);
        var preserved = lessons.Concat(removed).Count(l => protectedKeys.Contains(WorkloadCalculation.Origin(draftId, l)));
        lessons = lessons.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(draftId, l))).ToArray();
        removed = removed.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(draftId, l))).ToArray();
        var keys = lessons.Concat(removed).Select(l => WorkloadCalculation.Origin(draftId, l)).ToHashSet(StringComparer.Ordinal);
        var own = current.Lessons.Where(l => l.OriginKey is not null && keys.Contains(l.OriginKey)).ToDictionary(l => l.OriginKey!);
        var max = current.Lessons.Concat(current.CancelledLessons ?? []).Select(l => l.Id).DefaultIfEmpty().Max();
        var added = 0; var updated = 0;
        var rows = new List<PublicLesson>();
        foreach (var lesson in lessons)
        {
            var key = WorkloadCalculation.Origin(draftId, lesson);
            own.TryGetValue(key, out var old);
            if (old is null) added++; else updated++;
            var participants = lesson.Participants.Select(p => new PublicParticipant(data["groups"].Single(g => g.Id == p.GroupId).Name, p.Subgroup, p.GroupId)).ToArray();
            string Name(string kind, int id) => data[kind].Single(x => x.Id == id).Name;
            rows.Add(new(old?.Id ?? checked(++max), participants[0].Group, lesson.Date.ToString("dd.MM.yyyy"), lesson.StartsAt.ToString("HH:mm"), lesson.EndsAt.ToString("HH:mm"),
                Name("subjects", lesson.SubjectId), Name("teachers", lesson.TeacherId), Name("rooms", lesson.RoomId), lesson.Date.ToString("yyyy-MM-dd"),
                participants, lesson.Kind, WeekType: lesson.WeekLabel, OriginKey: key, ReplacementStatus: lesson.ComputerRoomFallback && !ComputerRoomFallback.HasAll(data["rooms"].Single(r => r.Id == lesson.RoomId), lesson.EquipmentIds) ? ComputerRoomFallback.PublicStatus : null, TeacherId: lesson.TeacherId, RoomId: lesson.RoomId, GroupId: participants[0].GroupId));
        }
        var all = current.Lessons.Where(l => l.OriginKey is null || !keys.Contains(l.OriginKey)).Concat(rows).OrderBy(l => l.Id).ToArray();
        var groups = (current.Groups ?? []).Concat(all.SelectMany(l => l.Participants?.Select(p => p.Group) ?? [l.Group])).Distinct().Order().ToArray();
        var removedCount = removed.Count(l => own.ContainsKey(WorkloadCalculation.Origin(draftId, l)));
        var snapshot = current with { Revision = 0, BaseRevision = current.Revision, Lessons = all, Groups = groups, PublicationKind = null };
        return new(Guid.NewGuid(), draftId, draftVersion, current.Revision, snapshot, added, updated, removedCount, selection, PreservedLiveEdits: preserved);
    }
    public async Task<IResult> Preview(Guid id, HttpContext http, CancellationToken ct, GeneratedLessonKey[]? selection = null)
    {
        var data = await catalog.ReadAsync(http, ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        CalculatedLesson[] lessons, removed; int version;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,version,removed_payload::text FROM generated_drafts WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(id);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            lessons = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(0), Json)!; version = reader.GetInt32(1); removed = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(2), Json)!;
        }
        if (selection is not null)
        {
            if (selection.Length is < 1 or > 200 || selection.Any(x => x is null || x.WorkloadId <= 0 || x.Number <= 0) ||
                selection.Select(x => (x.WorkloadId, x.Number)).Distinct().Count() != selection.Length ||
                selection.Any(x => !lessons.Concat(removed).Any(l => l.WorkloadId == x.WorkloadId && l.Number == x.Number)))
                return Results.BadRequest(new { message = "Выберите от 1 до 200 разных занятий этого черновика." });
            lessons = lessons.Where(l => selection.Any(x => x.WorkloadId == l.WorkloadId && x.Number == l.Number)).ToArray();
            removed = removed.Where(l => selection.Any(x => x.WorkloadId == l.WorkloadId && x.Number == l.Number)).ToArray();
        }
        var current = await published.Read(ct,connection,tx);
        var protectedKeys = (current.ProtectedOrigins ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (var lesson in lessons.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(id, l))))
            if (Validate(lesson, data) is {} error) return Results.Conflict(new { message = error });
        var plan = Build(id, version, lessons, removed, current, data, selection);
        if (plan.Snapshot.Lessons.Length > PublicScheduleLimits.MaxLessons || (plan.Snapshot.Groups?.Length ?? 0) > 5000) return Results.BadRequest(new { message = "Превышен предел публичного снимка." });
        await using var save = new NpgsqlCommand("INSERT INTO generated_publication_plans(id,draft_id,payload) VALUES ($1,$2,$3)", connection, tx);
        save.Parameters.AddWithValue(plan.Id); save.Parameters.AddWithValue(id); save.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(plan, Json));
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        lessons = lessons.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(id, l))).ToArray();
        removed = removed.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(id, l))).ToArray();
        var keys = lessons.Select(l => WorkloadCalculation.Origin(id, l)).ToHashSet(StringComparer.Ordinal);
        var removedKeys = removed.Select(l => WorkloadCalculation.Origin(id, l)).ToHashSet(StringComparer.Ordinal);
        return Results.Ok(new { plan.Id, plan.BaseRevision, plan.Added, plan.Updated, plan.Removed, selection = plan.Selection,
            plan.PreservedLiveEdits,
            computerReserveApprovalCount = ComputerReserveApprovalCount(lessons, removed),
            exceptions = lessons.Where(CanApprove).Select(l => Describe(l, data)).ToArray(),
            lessons = plan.Snapshot.Lessons.Where(l => l.OriginKey is not null && keys.Contains(l.OriginKey)),
            removedLessons = current.Lessons.Where(l => l.OriginKey is not null && removedKeys.Contains(l.OriginKey)) });
    }
    public async Task<IResult> Confirm(Guid id, Guid planId, HttpContext http, CancellationToken ct, GeneratedLessonKey[]? approved = null, int? computerReserveCount = null)
    {
        var data = await catalog.ReadAsync(http, ct);
        ScheduleSnapshot snapshot;
        await using (var connection = await source.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await PlanningStore.Lock(connection, tx, ct);
            long? existing;
            await using (var cmd = new NpgsqlCommand("SELECT publication_revision FROM generated_publication_plans WHERE id=$1 AND draft_id=$2 FOR UPDATE", connection, tx))
            {
                cmd.Parameters.AddWithValue(planId); cmd.Parameters.AddWithValue(id);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return Results.NotFound();
                existing = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            }
            if (existing is long revision)
            {
                await using var cmd = new NpgsqlCommand("SELECT convert_to(payload::text,'UTF8') FROM publications WHERE revision=$1", connection, tx);
                cmd.Parameters.AddWithValue(revision);
                await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
                if (!await reader.ReadAsync(ct)) return Results.NotFound();
                await using var content = reader.GetStream(0);
                snapshot = (await JsonSerializer.DeserializeAsync<ScheduleSnapshot>(content, Json, ct))!;
            }
            else
            {
                GeneratedPublicationPlan plan;
                await using (var cmd = new NpgsqlCommand("SELECT convert_to(payload::text,'UTF8') FROM generated_publication_plans WHERE id=$1", connection, tx))
                {
                    cmd.Parameters.AddWithValue(planId);
                    await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
                    if (!await reader.ReadAsync(ct)) return Results.NotFound();
                    await using var content = reader.GetStream(0);
                    plan = (await JsonSerializer.DeserializeAsync<GeneratedPublicationPlan>(content, Json, ct))!;
                }
                CalculatedLesson[] lessons, removed; int version; Guid calculationId;
                await using (var cmd = new NpgsqlCommand("SELECT payload::text,version,removed_payload::text,calculation_id FROM generated_drafts WHERE id=$1 FOR UPDATE", connection, tx))
                {
                    cmd.Parameters.AddWithValue(id);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    if (!await reader.ReadAsync(ct)) return Results.NotFound();
                    lessons = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(0), Json)!; version = reader.GetInt32(1); removed = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(2), Json)!; calculationId = reader.GetGuid(3);
                }
                if (version != plan.DraftVersion) return Results.Conflict(new { message = "Черновик изменился. Подготовьте новый просмотр публикации." });
                if (plan.Selection is not null) lessons = lessons.Where(l => plan.Selection.Any(x => x.WorkloadId == l.WorkloadId && x.Number == l.Number)).ToArray();
                if (plan.Selection is not null) removed = removed.Where(l => plan.Selection.Any(x => x.WorkloadId == l.WorkloadId && x.Number == l.Number)).ToArray();
                var current = await published.Read(ct,connection,tx);
                if (current.Revision != plan.BaseRevision) return Results.Conflict(new { message = "Публичное расписание изменилось. Подготовьте новый просмотр публикации." });
                var protectedKeys = (current.ProtectedOrigins ?? []).ToHashSet(StringComparer.Ordinal);
                lessons = lessons.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(id, l))).ToArray();
                removed = removed.Where(l => !protectedKeys.Contains(WorkloadCalculation.Origin(id, l))).ToArray();
                var candidates = lessons.Where(CanApprove).Select(Key).ToHashSet();
                if (computerReserveCount is int expected &&
                    (expected <= 0 || ComputerReserveApprovalCount(lessons, removed) != expected))
                    return Results.Conflict(new { message = "Групповое подтверждение работает только для указанного числа резервных пар без ПК, без ручных исключений и удалений. Подготовьте новый просмотр." });
                var allowed = computerReserveCount is null ? approved?.ToHashSet() ?? [] : candidates;
                if (approved is not null && (approved.Length is < 1 or > 200 || allowed.Count != approved.Length || !allowed.IsSubsetOf(candidates)))
                    return Results.BadRequest(new { message = "Подтвердите только отмеченные исключения из этого просмотра." });
                if (!candidates.SetEquals(allowed))
                    return Results.Conflict(new { message = "Подтвердите каждое исключение или подготовьте публикацию без неё." });
                foreach (var lesson in lessons) if (Validate(lesson, data) is {} error) return Results.Conflict(new { message = error });
                var workloadIds = lessons.Select(l => l.WorkloadId).Distinct().ToArray();
                var workloadData = new Dictionary<int, WorkloadInput>();
                if (workloadIds.Length > 0)
                {
                    await using var cmd = new NpgsqlCommand("SELECT id,payload::text FROM planning_workload WHERE id=ANY($1)", connection, tx);
                    cmd.Parameters.AddWithValue(workloadIds);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) workloadData.Add(reader.GetInt32(0), JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(1), Json)!);
                }
                if (workloadData.Count != workloadIds.Length) return Results.Conflict(new { message = "Исходная нагрузка удалена. Публикация невозможна." });
                CalendarInput? calendar = null;
                if (lessons.Length > 0)
                {
                    await using var cmd = new NpgsqlCommand("SELECT c.payload::text FROM workload_calculations x JOIN planning_calendars c ON c.id=(x.payload->>'calendarId')::int WHERE x.id=$1", connection, tx);
                    cmd.Parameters.AddWithValue(calculationId);
                    if (await cmd.ExecuteScalarAsync(ct) is not string value) return Results.Conflict(new { message = "Исходный календарь удалён. Публикация невозможна." });
                    calendar = JsonSerializer.Deserialize<CalendarInput>(value, Json)!;
                }
                // Computer-room waiver never waives the calendar, attendance, or conflict checks.
                bool IsException(CalculatedLesson lesson) => lesson.ManualMoveWarnings is { Length: > 0 } && allowed.Contains(Key(lesson));
                foreach (var lesson in lessons)
                {
                    var workload = workloadData[lesson.WorkloadId];
                    var weekday = lesson.Date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)lesson.Date.DayOfWeek;
                    if (lesson.SubjectId != workload.SubjectId || lesson.Kind != workload.Kind || !workload.TeacherIds.Contains(lesson.TeacherId) ||
                        lesson.Date.Year is < 2000 or > 2100 || lesson.StartsAt >= lesson.EndsAt || (lesson.EndsAt - lesson.StartsAt).TotalMinutes != workload.DurationMinutes ||
                        !lesson.Participants.Select(p => (p.GroupId, p.Subgroup)).ToHashSet().SetEquals(workload.Participants.Select(p => (p.GroupId, p.Subgroup))) ||
                        !lesson.EquipmentIds.ToHashSet().SetEquals(workload.EquipmentIds) ||
                        !IsException(lesson) && (lesson.Date < workload.From || lesson.Date > workload.To || lesson.Date < calendar!.From || lesson.Date > calendar.To || calendar.ExcludedDates.Contains(lesson.Date) || !CalendarStore.AllowsWeek(calendar, workload, lesson.Date) ||
                        lesson.WeekLabel is not null && !string.Equals(lesson.WeekLabel, CalendarStore.WeekLabel(calendar, lesson.Date), StringComparison.Ordinal) ||
                        !calendar.Slots.Any(s => s.Weekday == weekday && s.StartsAt <= lesson.StartsAt && s.EndsAt >= lesson.EndsAt)))
                        return Results.Conflict(new { message = $"Занятие нагрузки №{lesson.WorkloadId} не соответствует текущим нагрузке или календарю. Исправьте черновик или выполните новый расчёт." });
                }
                var forcedLessons = lessons.Where(IsException).ToArray();
                var weekExceptions = forcedLessons.GroupBy(l => (l.WorkloadId, Week: WorkloadCalculation.WeekStart(l.Date))).ToDictionary(g => g.Key, g => g.Count());
                var counts = await WorkloadCalculation.AssignedCounts(connection, tx, workloadIds, ct);
                var weeks = await WorkloadCalculation.AssignedWeeks(connection, tx, workloadData.Where(x => x.Value.HasWeeklyLimit).Select(x => x.Key).ToArray(), ct);
                if (workloadData.Any(x => counts.GetValueOrDefault(x.Key) > x.Value.LessonCount) ||
                    weeks.Any(w => w.Value - weekExceptions.GetValueOrDefault(w.Key) > workloadData[w.Key.WorkloadId].WeeklyLimit(w.Key.Week)))
                    return Results.Conflict(new { message = "Размещённый объём превышает текущую нагрузку или её недельный предел. Исправьте черновики." });
                var fresh = Build(id, version, lessons, removed, current, data, plan.Selection);
                // Базовая версия уже совпадает: остальные занятия в обоих снимках одинаковы.
                // Сравниваем изменяемые пары и итоговые группы, не сериализуя сотни тысяч чужих занятий.
                var changedKeys = lessons.Concat(removed).Select(l => WorkloadCalculation.Origin(id, l)).ToHashSet(StringComparer.Ordinal);
                PublicLesson[] Changed(ScheduleSnapshot s) => s.Lessons.Where(l => l.OriginKey is not null && changedKeys.Contains(l.OriginKey)).ToArray();
                if (JsonSerializer.Serialize(Changed(fresh.Snapshot), Json) != JsonSerializer.Serialize(Changed(plan.Snapshot), Json) ||
                    !(fresh.Snapshot.Groups ?? []).SequenceEqual(plan.Snapshot.Groups ?? [], StringComparer.Ordinal))
                    return Results.Conflict(new { message = "Справочники изменились. Подготовьте новый просмотр публикации." });
                // Исключение разрешает только пересечения с явно выбранной парой, а не между остальными.
                var approvedOrigins = forcedLessons.Select(l => WorkloadCalculation.Origin(id, l)).ToHashSet(StringComparer.Ordinal);
                var normalLessons = lessons.Where(l => !IsException(l)).ToArray();
                var dates = normalLessons.Select(l => l.Date.ToString("yyyy-MM-dd")).Distinct().ToArray();
                var occupied = new OccupancyIndex(await occupancy.Read(connection, tx, data, dates, null, null, ct));
                var blocks = (normalLessons.Length == 0 ? [] : await UnavailabilityStore.Read(connection, tx, ct))
                    .ToLookup(b => (b.Input.Kind, b.Input.ResourceId));
                long checks = 0;
                foreach (var lesson in normalLessons)
                {
                    var input = new LessonInput(lesson.Participants[0].GroupId, lesson.TeacherId, lesson.SubjectId, lesson.RoomId, lesson.Date, lesson.StartsAt, lesson.EndsAt, lesson.EquipmentIds);
                    ct.ThrowIfCancellationRequested();
                    var relevantBlocks = blocks[("teachers", lesson.TeacherId)].Concat(blocks[("rooms", lesson.RoomId)])
                        .Concat(lesson.Participants.Select(p => p.GroupId).Distinct().SelectMany(groupId => blocks[("groups", groupId)])).ToArray();
                    if (UnavailabilityStore.Conflict(input, relevantBlocks, lesson.Participants) is {} blocked) return Results.Conflict(new { message = blocked });
                    var origin = WorkloadCalculation.Origin(id, lesson);
                    var candidate = WorkloadCalculation.ToOccupancy("публикуемый черновик", lesson.Number, lesson, origin);
                    var neighbours = occupied.Neighbours(candidate).Where(l => l.OriginKey != origin && (l.OriginKey is null || !approvedOrigins.Contains(l.OriginKey))).ToArray();
                    checks += neighbours.Length + relevantBlocks.Length;
                    if (checks > 5000000) return Results.Conflict(new { message = "Слишком много проверок занятости; публикация не выполнена." });
                    var result = ScheduleOccupancy.Validate(candidate, null, neighbours);
                    if (result.Error is {} conflict) return Results.Conflict(new { message = $"Нагрузка №{lesson.WorkloadId}: {conflict}" });
                    if (result.Warnings.Length > 0) return Results.Conflict(new { message = "Есть неоднозначные ресурсы; полная проверка занятости невозможна. Уточните справочники." });
                }
                // A public archive can be loaded independently of Planning's revision sequence.
                // All Planning publishers share the advisory lock acquired above.
                if (plan.BaseRevision > 0)
                {
                    await using var advance = new NpgsqlCommand("""
                        SELECT setval(pg_get_serial_sequence('publications','revision'),
                                      GREATEST($1,last_value), true)
                        FROM publications_revision_seq WHERE NOT is_called OR last_value < $1
                        """, connection, tx);
                    advance.Parameters.AddWithValue(plan.BaseRevision);
                    await advance.ExecuteNonQueryAsync(ct);
                }
                await using var create = new NpgsqlCommand("INSERT INTO publications(payload) VALUES ('{}'::jsonb) RETURNING revision", connection, tx);
                var next = (long)(await create.ExecuteScalarAsync(ct))!;
                snapshot = plan.Snapshot with { Revision = next };
                // Reuse the saved preview in PostgreSQL rather than serializing two whole copies in Planning.
                await using (var save = new NpgsqlCommand("""
                    UPDATE publications p SET payload=jsonb_set(g.payload->'snapshot','{revision}',to_jsonb(p.revision))
                    FROM generated_publication_plans g WHERE p.revision=$1 AND g.id=$2
                    """, connection, tx))
                {
                    save.Parameters.AddWithValue(next); save.Parameters.AddWithValue(planId);
                    await save.ExecuteNonQueryAsync(ct);
                }
                await using (var link = new NpgsqlCommand("""
                    UPDATE generated_publication_plans
                    SET publication_revision=$1,payload=jsonb_set(payload,'{approvedExceptions}',$2::jsonb) WHERE id=$3
                    """, connection, tx))
                {
                    link.Parameters.AddWithValue(next);
                    var audit = lessons.Where(l => allowed.Contains(Key(l))).Select(l => Describe(l, data)).ToArray();
                    link.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(audit, Json));
                    link.Parameters.AddWithValue(planId);
                    await link.ExecuteNonQueryAsync(ct);
                }
            }
            await tx.CommitAsync(ct);
        }
        return await planning.Deliver(snapshot, ct);
    }
}
