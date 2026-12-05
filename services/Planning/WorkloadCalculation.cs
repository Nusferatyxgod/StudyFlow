using System.Diagnostics;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record WorkloadCalculationInput(int CalendarId, int[] WorkloadIds, bool SpreadAcrossDays = false, bool SpreadGroupDays = false, bool MinimizeGroupGaps = false, bool PreferEarlier = false, bool AllowUnverifiedCapacity = false, bool BalanceStudentDay = false, bool AllowComputerRoomFallback = false);
record CalculatedLesson(int WorkloadId, int Number, int SubjectId, string Kind, WorkloadParticipant[] Participants,
    int TeacherId, int RoomId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int[] EquipmentIds, string? WeekLabel = null, bool CapacityUnchecked = false, string[]? ManualMoveWarnings = null, bool ComputerRoomFallback = false, bool RoomTypeMismatch = false);
record UnplacedWeek(DateOnly WeekStart, int Count, string Reason);
record UnplacedWorkload(int WorkloadId, int Count, string Reason, UnplacedWeek[]? Weeks = null);
record WorkloadVersion(int Id, int Version);
record WorkloadCalculationSnapshot(int CalendarId, int CalendarVersion, WorkloadVersion[] WorkloadVersions,
    CalculatedLesson[] Placed, UnplacedWorkload[] Unplaced, string[] Warnings, Dictionary<int, int>? AssignedCounts = null);
record GeneratedLessonChange(int Version, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int TeacherId, int RoomId, bool CheckOnly = false, bool ConfirmConflicts = false);
record CalculationProgress(string Phase, int? Current = null, int? Total = null, int? Placed = null, int? Pass = null, CalculatedLesson? Lesson = null);

sealed partial class WorkloadCalculation(NpgsqlDataSource source, CatalogClient catalog, OccupancyReader occupancy, PublishedClient published)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static async Task<Dictionary<int, int>> AssignedCounts(NpgsqlConnection connection, NpgsqlTransaction tx, int[] workloadIds, CancellationToken ct, Guid? excludeDraft = null)
    {
        if (workloadIds.Length == 0) return [];
        await using var cmd = new NpgsqlCommand("SELECT (lesson->>'workloadId')::int,count(*)::int FROM generated_drafts d, jsonb_array_elements(d.payload) lesson WHERE (lesson->>'workloadId')::int=ANY($1) AND ($2::uuid IS NULL OR d.id<>$2) GROUP BY (lesson->>'workloadId')::int", connection, tx);
        cmd.Parameters.AddWithValue(workloadIds);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)excludeDraft ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var counts = new Dictionary<int, int>();
        while (await reader.ReadAsync(ct)) counts.Add(reader.GetInt32(0), reader.GetInt32(1));
        return counts;
    }
    internal static DateOnly WeekStart(DateOnly date) => date.AddDays(-((int)date.DayOfWeek + 6) % 7);
    internal static async Task<Dictionary<(int WorkloadId, DateOnly Week), int>> AssignedWeeks(NpgsqlConnection connection, NpgsqlTransaction tx, int[] workloadIds, CancellationToken ct, Guid? excludeDraft = null)
    {
        if (workloadIds.Length == 0) return [];
        await using var cmd = new NpgsqlCommand("SELECT d.payload::text FROM generated_drafts d WHERE ($2::uuid IS NULL OR d.id<>$2) AND EXISTS (SELECT 1 FROM jsonb_array_elements(d.payload) lesson WHERE (lesson->>'workloadId')::int=ANY($1))", connection, tx);
        cmd.Parameters.AddWithValue(workloadIds);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)excludeDraft ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var wanted = workloadIds.ToHashSet();
        var counts = new Dictionary<(int, DateOnly), int>();
        while (await reader.ReadAsync(ct))
            foreach (var lesson in JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(0), Json)!.Where(l => wanted.Contains(l.WorkloadId)))
            { var key = (lesson.WorkloadId, WeekStart(lesson.Date)); counts[key] = counts.GetValueOrDefault(key) + 1; }
        return counts;
    }
    internal static async Task<HashSet<(int WorkloadId, DateOnly Date)>> AssignedDays(NpgsqlConnection connection, NpgsqlTransaction tx, int[] workloadIds, CancellationToken ct, Guid? excludeDraft = null)
    {
        if (workloadIds.Length == 0) return [];
        await using var cmd = new NpgsqlCommand("SELECT DISTINCT (lesson->>'workloadId')::int, lesson->>'date' FROM generated_drafts d, jsonb_array_elements(d.payload) lesson WHERE (lesson->>'workloadId')::int=ANY($1) AND ($2::uuid IS NULL OR d.id<>$2)", connection, tx);
        cmd.Parameters.AddWithValue(workloadIds);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)excludeDraft ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var days = new HashSet<(int, DateOnly)>();
        while (await reader.ReadAsync(ct)) days.Add((reader.GetInt32(0), DateOnly.ParseExact(reader.GetString(1), "yyyy-MM-dd")));
        return days;
    }
    internal static List<UnplacedWorkload> UnplacedAfterLimit(IEnumerable<WorkloadItem> workloads, Dictionary<int, int> assigned,
        IEnumerable<CalculatedLesson> placed, IEnumerable<UnplacedWorkload> known)
    {
        var counts = placed.GroupBy(x => x.WorkloadId).ToDictionary(g => g.Key, g => g.Count());
        var reasons = known.ToDictionary(x => x.WorkloadId, x => x.Reason);
        return workloads.Select(w => new { w.Id, Remaining = w.Input.LessonCount - assigned.GetValueOrDefault(w.Id) - counts.GetValueOrDefault(w.Id) })
            .Where(x => x.Remaining > 0)
            .Select(x => new UnplacedWorkload(x.Id, x.Remaining, reasons.GetValueOrDefault(x.Id) ??
                "Первый проход остановлен по пределу поиска; оставшиеся варианты проверены не полностью."))
            .ToList();
    }
    internal static UnplacedWorkload[] DescribeUnplacedWeeks(PreparedCalculation input,
        IEnumerable<CalculatedLesson> placed, IEnumerable<UnplacedWorkload> unplaced)
    {
        var workloads = input.Workloads.ToDictionary(w => w.Id, w => w.Input);
        var weeks = input.Weeks.ToDictionary(w => (w.WorkloadId, w.Week), w => w.Count);
        foreach (var lesson in placed)
        {
            var key = (lesson.WorkloadId, WeekStart(lesson.Date));
            weeks[key] = weeks.GetValueOrDefault(key) + 1;
        }
        var slots = input.Slots.ToLookup(slot => WeekStart(slot.Date));
        return unplaced.Select(item =>
        {
            var workload = workloads[item.WorkloadId];
            if (workload.WeekTargets is not { } targets) return item;
            var missing = targets.Select(target =>
            {
                var count = target.LessonCount - weeks.GetValueOrDefault((item.WorkloadId, target.WeekStart));
                var compatible = slots[target.WeekStart].Any(slot => slot.Date >= workload.From && slot.Date <= workload.To &&
                    CalendarStore.AllowsWeek(input.Calendar.Input, workload, slot.Date) && (slot.End - slot.Start).TotalMinutes >= workload.DurationMinutes);
                return new UnplacedWeek(target.WeekStart, count, compatible ? item.Reason : "В этой неделе нет подходящих интервалов в календаре.");
            }).Where(week => week.Count > 0).ToArray();
            // Внутри части целевой объём может быть временно уменьшен.
            return missing.Sum(week => week.Count) == item.Count ? item with { Weeks = missing } : item;
        }).ToArray();
    }

    public async Task<IResult> Preview(WorkloadCalculationInput request, HttpContext http, CancellationToken ct, Action<CalculationProgress>? progress = null)
    {
        var (input, error) = await Capture(request, http, ct, progress);
        if (error is not null) return error;
        var id = Guid.NewGuid();
        var computed = Calculate(input!, id, ct, progress);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("INSERT INTO workload_calculations(id,payload) VALUES ($1,$2)", connection);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(computed.Snapshot, Json));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Ok(computed.Response);
    }

    public async Task<(PreparedCalculation? Input, IResult? Error)> Capture(WorkloadCalculationInput request, HttpContext http, CancellationToken ct, Action<CalculationProgress>? progress = null, bool large = false)
    {
        if (request.CalendarId <= 0 || request.WorkloadIds is null || request.WorkloadIds.Length < 1 || request.WorkloadIds.Length > (large ? 1000 : 50) || request.WorkloadIds.Any(x => x <= 0) || request.WorkloadIds.Distinct().Count() != request.WorkloadIds.Length)
            return (null, Results.BadRequest(new { message = $"Выберите календарь и от 1 до {(large ? 1000 : 50)} разных записей нагрузки." }));
        progress?.Invoke(new("catalog"));
        var data = await catalog.ReadAsync(http, ct);
        progress?.Invoke(new("waiting"));
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        var result = await CaptureLocked(request, data, connection, tx, ct, progress, large);
        if (result.Error is null) await tx.CommitAsync(ct);
        return result;
    }

    private async Task<(PreparedCalculation? Input, IResult? Error)> CaptureLocked(WorkloadCalculationInput request,
        Dictionary<string, CatalogItem[]> data, NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct,
        Action<CalculationProgress>? progress = null, bool large = false, PartialDraft? partial = null)
    {
        if (request.CalendarId <= 0 || request.WorkloadIds is null || request.WorkloadIds.Length < 1 || request.WorkloadIds.Length > (large ? 1000 : 50) || request.WorkloadIds.Any(x => x <= 0) || request.WorkloadIds.Distinct().Count() != request.WorkloadIds.Length)
            return (null, Results.BadRequest(new { message = $"Выберите календарь и от 1 до {(large ? 1000 : 50)} разных записей нагрузки." }));
        CalendarItem calendar;
        await using (var cmd = new NpgsqlCommand("SELECT version,payload::text FROM planning_calendars WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(request.CalendarId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return (null, Results.BadRequest(new { message = "Календарь не найден. Обновите список." }));
            calendar = new(request.CalendarId, reader.GetInt32(0), JsonSerializer.Deserialize<CalendarInput>(reader.GetString(1), Json)!);
        }
        var workloads = new List<WorkloadItem>();
        await using (var cmd = new NpgsqlCommand("SELECT id,version,payload::text FROM planning_workload WHERE id=ANY($1) ORDER BY id", connection, tx))
        {
            cmd.Parameters.AddWithValue(request.WorkloadIds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) workloads.Add(new(reader.GetInt32(0), reader.GetInt32(1), JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(2), Json)!));
        }
        if (workloads.Count != request.WorkloadIds.Length) return (null, Results.BadRequest(new { message = "Одна из записей нагрузки удалена. Обновите список." }));
        var assigned = await AssignedCounts(connection, tx, request.WorkloadIds, ct, partial?.Id);
        var assignedDays = request.SpreadAcrossDays ? await AssignedDays(connection, tx, request.WorkloadIds, ct, partial?.Id) : [];
        var weeks = await AssignedWeeks(connection, tx, workloads.Where(w => w.Input.HasWeeklyLimit).Select(w => w.Id).ToArray(), ct, partial?.Id);
        if (workloads.Any(w => assigned.GetValueOrDefault(w.Id) > w.Input.LessonCount))
            return (null, Results.Conflict(new { message = "В черновиках уже больше занятий, чем указано в изменённой нагрузке. Сначала исправьте нагрузку или черновики." }));
        if (workloads.Any(w => w.Input.WeekTargets is not null && weeks.Any(week => week.Key.WorkloadId == w.Id && week.Value > w.Input.WeeklyLimit(week.Key.Week))))
            return (null, Results.Conflict(new { message = "В черновиках уже есть пары сверх заданного объёма конкретной недели. Сначала исправьте нагрузку или черновики." }));
        if (workloads.Sum(w => w.Input.LessonCount - assigned.GetValueOrDefault(w.Id)) > (large ? 10000 : 200)) return (null, Results.BadRequest(new { message = $"В одном расчёте допустимо не более {(large ? 10000 : 200)} ещё не размещённых занятий." }));
        var slots = new List<(DateOnly Date, TimeOnly Start, TimeOnly End)>();
        for (var day = calendar.Input.From; day <= calendar.Input.To; day = day.AddDays(1))
        {
            if (calendar.Input.ExcludedDates.Contains(day)) continue;
            var weekday = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;
            slots.AddRange(calendar.Input.Slots.Where(s => s.Weekday == weekday).Select(s => (day, s.StartsAt, s.EndsAt)));
        }
        if (slots.Count > 5000) return (null, Results.BadRequest(new { message = "В календаре более 5000 интервалов. Сократите период или число интервалов." }));
        var dates = slots.Select(s => s.Date.ToString("yyyy-MM-dd")).Distinct().ToArray();
        progress?.Invoke(new("occupancy"));
        var occupied = dates.Length == 0 ? [] : await occupancy.Read(connection, tx, data, dates, null, null, ct);
        if (partial is not null)
        {
            var selected = request.WorkloadIds.ToHashSet();
            var excluded = partial.Lessons.Where(x => selected.Contains(x.WorkloadId)).Select(x => Origin(partial.Id, x)).ToHashSet();
            occupied = occupied.Where(x => x.OriginKey is null || !excluded.Contains(x.OriginKey)).ToArray();
        }
        var blocks = await UnavailabilityStore.Read(connection, tx, ct);
        return (new(request, calendar, workloads.ToArray(), data, assigned,
            assignedDays.Select(x => new AssignedDay(x.WorkloadId, x.Date)).ToArray(),
            weeks.Select(x => new AssignedWeek(x.Key.WorkloadId, x.Key.Week, x.Value)).ToArray(),
            slots.Select(x => new CalculationSlot(x.Date, x.Start, x.End)).ToArray(), occupied.ToArray(), blocks.ToArray()), null);
    }

    internal static ComputedCalculation Calculate(PreparedCalculation prepared, Guid calculationId, CancellationToken ct,
        Action<CalculationProgress>? progress = null, int solverSeconds = 5,
        CalculationCheckpoint? resume = null, Action<CalculationCheckpoint>? checkpoint = null, bool includeWeekCoverage = true)
    {
        var qualityWatch = Stopwatch.StartNew();
        var request = prepared.Request;
        if (resume is not null && request.AllowComputerRoomFallback)
            resume = resume with { Lessons = resume.Lessons.Where(l => !l.ComputerRoomFallback).ToArray() };
        var calendar = prepared.Calendar;
        var workloads = prepared.Workloads.ToList();
        var data = prepared.Data;
        var assigned = prepared.Assigned;
        var assignedDays = prepared.AssignedDays.Select(x => (x.WorkloadId, x.Date)).ToHashSet();
        var weeks = prepared.Weeks.ToDictionary(x => (x.WorkloadId, x.Week), x => x.Count);
        var slots = prepared.Slots.Select(x => (x.Date, x.Start, x.End)).ToList();
        var occupied = prepared.Occupied;
        var blocks = prepared.Blocks;
        var byDate = occupied.ToLookup(x => x.Date);
        var occupiedGroupDays = new HashSet<(int GroupId, DateOnly Date)>();
        if (request.SpreadGroupDays)
            foreach (var lesson in occupied)
                if (DateOnly.TryParseExact(lesson.Date, "yyyy-MM-dd", out var date))
                    foreach (var key in lesson.Groups.SelectMany(g => g.Keys))
                        if (key.StartsWith("groups:id:", StringComparison.Ordinal) && int.TryParse(key.AsSpan("groups:id:".Length), out var groupId))
                            occupiedGroupDays.Add((groupId, date));
        var initialLimitReached = false;
        var gapContext = request.MinimizeGroupGaps ? GroupGapEvaluation.Prepare(slots.ToArray(), occupied, workloads.SelectMany(w => w.Input.Participants), ct) : new GroupGapContext([], []);
        List<CalculatedLesson>? bestPlaced = null;
        List<UnplacedWorkload>? bestUnplaced = null;
        HashSet<string>? bestWarnings = null;
        long attempts = 0;
        long earlyChecks = 0;
        long comparisons = 0;
        int MatchingSlotCount(WorkloadItem w) => slots.Count(s => s.Date >= w.Input.From && s.Date <= w.Input.To && CalendarStore.AllowsWeek(calendar.Input, w.Input, s.Date) && (s.End - s.Start).TotalMinutes >= w.Input.DurationMinutes);
        for (var pass = 0; pass < 2; pass++)
        {
        var placed = new List<CalculatedLesson>();
        var placedOccupancy = new OccupancyIndex(occupied);
        var unplaced = new List<UnplacedWorkload>();
        var warnings = new HashSet<string>();
        var retryUseful = false;
        var limitReached = false;
        var processed = 0;
        foreach (var workload in workloads.OrderBy(MatchingSlotCount).ThenBy(w => w.Input.TeacherIds.Length).ThenByDescending(w => w.Input.Participants.Length).ThenBy(w => pass == 0 ? w.Id : -w.Id))
        {
            progress?.Invoke(new("sequential", ++processed, workloads.Count, placed.Count, pass + 1));
            var input = workload.Input;
            var remaining = input.LessonCount - assigned.GetValueOrDefault(workload.Id);
            if (remaining == 0) continue;
            var groups = input.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
            var teachers = data["teachers"].Where(t => input.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(input.SubjectId)).OrderBy(t => t.Name).ThenBy(t => t.Id).ToArray();
            var invalid = !data["subjects"].Any(x => x.Id == input.SubjectId) || groups.Any(g => g is null) || input.EquipmentIds.Any(id => !data["equipment"].Any(e => e.Id == id));
            var missingSize = groups.Any(g => g?.StudentCount is null);
            var rooms = data["rooms"].Where(r => CapacityPolicy.Allows(groups, r, request.AllowUnverifiedCapacity, out _) && (input.EquipmentIds.Length == 0 || r.EquipmentKnown && input.EquipmentIds.All(r.EquipmentIds.Contains))).OrderBy(r => { CapacityPolicy.Allows(groups, r, request.AllowUnverifiedCapacity, out var uncheckedCapacity); return uncheckedCapacity; }).ThenBy(r => r.Name).ThenBy(r => r.Id).ToArray();
            string? reason = invalid ? "Запись справочника удалена; исправьте нагрузку." : input.TeacherIds.Length == 0 ? "Допустимые преподаватели не указаны." :
                teachers.Length != input.TeacherIds.Length ? "Выбранный преподаватель удалён или больше не закреплён за дисциплиной." : missingSize && !request.AllowUnverifiedCapacity ? "Численность группы неизвестна; вместимость проверить невозможно." :
                rooms.Length == 0 ? WorkloadEvidence.NoRoom(input, groups, data, request.AllowUnverifiedCapacity) : null;
            if (reason is not null) { unplaced.Add(new(workload.Id, remaining, reason)); continue; }
            var earlyBlocks = blocks.Where(b => b.Input.Kind == "groups" && input.Participants.Any(p => p.GroupId == b.Input.ResourceId) ||
                b.Input.Kind == "teachers" && input.TeacherIds.Contains(b.Input.ResourceId)).ToArray();
            var roomBlocks = blocks.Where(b => b.Input.Kind == "rooms" && rooms.Any(r => r.Id == b.Input.ResourceId)).ToArray();
            var matching = slots.Where(s => s.Date >= input.From && s.Date <= input.To && CalendarStore.AllowsWeek(calendar.Input, input, s.Date) && (s.End - s.Start).TotalMinutes >= input.DurationMinutes).ToArray();
            for (var number = 1; number <= remaining; number++)
            {
                CalculatedLesson? chosen = null;
                var evidence = new WorkloadEvidence();
                foreach (var slot in matching)
                {
                    if (input.WeeklyLimit(WeekStart(slot.Date)) is {} max && weeks.GetValueOrDefault((workload.Id, WeekStart(slot.Date))) + placed.Count(p => p.WorkloadId == workload.Id && WeekStart(p.Date) == WeekStart(slot.Date)) >= max)
                    { evidence.Weekly(slot.Date, slot.Start); continue; }
                    foreach (var teacher in teachers)
                    {
                        ct.ThrowIfCancellationRequested();
                        var end = slot.Start.AddMinutes(input.DurationMinutes);
                        var precheck = new StudyFlow.Shared.LessonInput(input.Participants[0].GroupId, teacher.Id, input.SubjectId, 0, slot.Date, slot.Start, end, input.EquipmentIds);
                        comparisons += earlyBlocks.Length;
                        if (++earlyChecks > 300000 || comparisons > 5000000) { limitReached = true; goto PassFinished; }
                        if (UnavailabilityStore.Conflict(precheck, earlyBlocks, input.Participants) is {} unavailableEarly) { evidence.Unavailable(slot.Date, slot.Start, unavailableEarly); continue; }
                        var dateKey = slot.Date.ToString("yyyy-MM-dd");
                        var earlyCandidate = new OccupiedLesson("результат расчёта", placed.Count + 1, dateKey, slot.Start.ToString("HH:mm"), end.ToString("HH:mm"),
                            input.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{teacher.Id}"], []);
                        var earlyNeighbours = placedOccupancy.Neighbours(earlyCandidate);
                        comparisons += earlyNeighbours.Length;
                        if (comparisons > 5000000) { limitReached = true; goto PassFinished; }
                        var earlyResult = ScheduleOccupancy.Validate(earlyCandidate, null, earlyNeighbours);
                        if (earlyResult.Error is {} earlyConflict) { evidence.Occupied(slot.Date, slot.Start, earlyConflict); continue; }
                        foreach (var room in rooms)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (++attempts > 300000)
                            {
                                limitReached = true; goto PassFinished;
                            }
                            comparisons += roomBlocks.Length;
                            if (comparisons > 5000000)
                            {
                                limitReached = true; goto PassFinished;
                            }
                            var manual = precheck with { RoomId = room.Id };
                            if (UnavailabilityStore.Conflict(manual, roomBlocks, input.Participants) is {} unavailable) { evidence.Unavailable(slot.Date, slot.Start, unavailable); continue; }
                            var candidate = new OccupiedLesson("результат расчёта", placed.Count + 1, slot.Date.ToString("yyyy-MM-dd"), slot.Start.ToString("HH:mm"), end.ToString("HH:mm"),
                                input.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{teacher.Id}"], [$"rooms:id:{room.Id}"]);
                            var neighbours = placedOccupancy.Neighbours(candidate);
                            comparisons += neighbours.Length;
                            if (comparisons > 5000000)
                            {
                                limitReached = true; goto PassFinished;
                            }
                            var result = ScheduleOccupancy.Validate(candidate, null, neighbours);
                            if (result.Error is {} conflict) { evidence.Occupied(slot.Date, slot.Start, conflict); continue; }
                            warnings.UnionWith(result.Warnings);
                            CapacityPolicy.Allows(groups, room, request.AllowUnverifiedCapacity, out var uncheckedCapacity);
                            chosen = new(workload.Id, number, input.SubjectId, input.Kind, input.Participants, teacher.Id, room.Id, slot.Date, slot.Start, end, input.EquipmentIds, CalendarStore.WeekLabel(calendar.Input, slot.Date), uncheckedCapacity);
                            if (uncheckedCapacity) warnings.Add("Некоторые пары имеют непроверенную вместимость: уточните численность групп и вместимость аудиторий и повторите расчёт. Сохранение недоступно.");
                            placedOccupancy.Add(candidate); break;
                        }
                        if (chosen is not null) break;
                    }
                    if (chosen is not null) break;
                }
                if (chosen is null)
                {
                    retryUseful |= evidence.HadOccupancy;
                    var detail = matching.Length == 0 ? WorkloadEvidence.NoSlot(input, calendar.Input, slots) : evidence.Describe(matching.Length);
                    unplaced.Add(new(workload.Id, remaining - number + 1, $"{detail} Последовательный поиск не гарантирует, что решения не существует.")); break;
                }
                placed.Add(chosen);
                progress?.Invoke(new("sequential_placed", processed, workloads.Count, placed.Count, pass + 1, chosen));
            }
        }
        PassFinished:
        if (limitReached)
        {
            initialLimitReached = true;
            if (bestPlaced is null)
            {
                bestPlaced = placed;
                bestUnplaced = UnplacedAfterLimit(workloads, assigned, placed, unplaced);
                bestWarnings = warnings;
                bestWarnings.Add("Первый проход достиг предела поиска; непроверенные варианты не считаются невозможными.");
            }
            else bestWarnings!.Add("Повторная попытка остановлена по пределу поиска; показан результат первой попытки.");
            break;
        }
        if (bestPlaced is null || placed.Count > bestPlaced.Count) { bestPlaced = placed; bestUnplaced = unplaced; bestWarnings = warnings; }
        if (unplaced.Count == 0 || !retryUseful || workloads.Count < 2) break;
        }
        var finalPlaced = bestPlaced!;
        var finalUnplaced = bestUnplaced!;
        var finalWarnings = bestWarnings!;
        var searchMethod = "sequential";
        var initialPlaced = finalPlaced.Count;
        var searchAttempted = false;
        var searchLimitReached = initialLimitReached;
        SearchDiagnostics? diagnostics = null;
        int SpreadScore(IEnumerable<CalculatedLesson> lessons) => lessons.Select(x => (x.WorkloadId, x.Date)).Distinct().Count(x => !assignedDays.Contains(x));
        int GroupDays(IEnumerable<CalculatedLesson> lessons) => lessons.SelectMany(x => x.Participants.Select(p => (p.GroupId, x.Date))).Distinct().Count(x => !occupiedGroupDays.Contains(x));
        int GapScore(IEnumerable<CalculatedLesson> lessons) => GroupGapEvaluation.Count(slots.ToArray(), gapContext, lessons);
        int PreferenceScore(IEnumerable<CalculatedLesson> lessons) => (request.SpreadAcrossDays ? SpreadScore(lessons) : 0) + (request.SpreadGroupDays ? GroupDays(lessons) : 0) - (request.MinimizeGroupGaps ? GapScore(lessons) : 0);
        int StartMinutes(IEnumerable<CalculatedLesson> lessons) => lessons.Sum(x => x.StartsAt.Hour * 60 + x.StartsAt.Minute);
        int UncheckedCount(IEnumerable<CalculatedLesson> lessons) => lessons.Count(x => x.CapacityUnchecked);
        var roomTypes = data["rooms"].ToDictionary(r => r.Id, r => r.RoomType);
        var subjectNames = data["subjects"].ToDictionary(s => s.Id, s => s.Name);
        var preferredKinds = workloads.ToDictionary(w => w.Id, w => RoomTypePreference.For(w.Input.Kind, subjectNames.GetValueOrDefault(w.Input.SubjectId)));
        int RoomMismatches(IEnumerable<CalculatedLesson> lessons) => lessons.Count(l => RoomTypePreference.Mismatch(preferredKinds[l.WorkloadId], roomTypes.GetValueOrDefault(l.RoomId)));
        bool Better(IReadOnlyCollection<CalculatedLesson> candidate, IReadOnlyCollection<CalculatedLesson> current) =>
            candidate.Count > current.Count || candidate.Count == current.Count &&
            (UncheckedCount(candidate) < UncheckedCount(current) || UncheckedCount(candidate) == UncheckedCount(current) &&
            (PreferenceScore(candidate) > PreferenceScore(current) || PreferenceScore(candidate) == PreferenceScore(current) &&
            (request.PreferEarlier && StartMinutes(candidate) < StartMinutes(current) ||
             includeWeekCoverage && (!request.PreferEarlier || StartMinutes(candidate) == StartMinutes(current)) && RoomMismatches(candidate) < RoomMismatches(current))));
        var initialNewDays = request.SpreadAcrossDays ? SpreadScore(finalPlaced) : (int?)null;
        var initialGroupDays = request.SpreadGroupDays ? GroupDays(finalPlaced) : (int?)null;
        var initialGaps = request.MinimizeGroupGaps ? GapScore(finalPlaced) : (int?)null;
        var initialStartMinutes = request.PreferEarlier ? StartMinutes(finalPlaced) : (int?)null;
        var incumbent = new CalculationCheckpoint(finalPlaced.ToArray(), finalWarnings.ToArray());
        if (resume is not null && Better(resume.Lessons, incumbent.Lessons)) incumbent = resume;
        void SaveCheckpoint(CalculationCheckpoint next)
        {
            if (!Better(next.Lessons, incumbent.Lessons)) return;
            incumbent = next;
            checkpoint?.Invoke(next);
        }
        checkpoint?.Invoke(incumbent);
        if (resume is not null && Better(resume.Lessons, finalPlaced))
        {
            finalPlaced = resume.Lessons.ToList();
            finalWarnings = resume.Warnings.ToHashSet();
            finalUnplaced = UnplacedAfterLimit(workloads, assigned, finalPlaced, []);
            searchMethod = "checkpoint";
        }
        if (finalUnplaced.Count > 0 || (request.SpreadAcrossDays || request.SpreadGroupDays || request.MinimizeGroupGaps || request.PreferEarlier || request.AllowUnverifiedCapacity && UncheckedCount(finalPlaced) > 0) && finalPlaced.Count > 0)
        {
            searchAttempted = true;
            var search = BoundedScheduleSearch.Find(workloads.ToArray(), assigned, slots.ToArray(), calendar.Input, data, byDate, blocks, weeks, assignedDays, occupiedGroupDays, gapContext, request.SpreadAcrossDays, request.SpreadGroupDays, request.MinimizeGroupGaps, ct, progress, request.PreferEarlier, request.AllowUnverifiedCapacity, finalPlaced, request.AllowComputerRoomFallback && includeWeekCoverage ? Math.Max(1, solverSeconds - Math.Clamp(solverSeconds / 4, 1, 5)) : solverSeconds, SaveCheckpoint, preferRoomType: includeWeekCoverage);
            searchLimitReached |= search.LimitReached;
            diagnostics = search.Diagnostics;
            if (search.Diagnostics.Outcome == "model_invalid") finalWarnings.Add("Дополнительный поиск не выполнен: модель решателя недействительна; показан последовательный результат.");
            if (search.Found && Better(search.Lessons, finalPlaced))
            {
                var previousReasons = finalUnplaced.ToDictionary(x => x.WorkloadId, x => x.Reason);
                var counts = search.Lessons.GroupBy(x => x.WorkloadId).ToDictionary(x => x.Key, x => x.Count());
                finalPlaced = search.Lessons.ToList();
                finalUnplaced = workloads.Select(w => new { w.Id, Remaining = w.Input.LessonCount - assigned.GetValueOrDefault(w.Id) - counts.GetValueOrDefault(w.Id) })
                    .Where(w => w.Remaining > 0)
                    .Select(w => new UnplacedWorkload(w.Id, w.Remaining, previousReasons.TryGetValue(w.Id, out var firstReason)
                        ? $"На первом проходе: {firstReason} После перестановок причина может отличаться."
                        : "Не все занятия удалось разместить с учётом ограничений; поиск не доказывает отсутствие решения."))
                    .ToList();
                finalWarnings = search.Warnings.ToHashSet(); searchMethod = "cp-sat";
                if (search.LimitReached) finalWarnings.Add("Решатель остановлен по времени; показан лучший найденный вариант без гарантии оптимума.");
            }
            else if (search.LimitReached) finalWarnings.Add("Ограниченный поиск остановлен по пределу; показан лучший сохранённый вариант.");
        }
        ct.ThrowIfCancellationRequested();
        ComputerFallbackReport? fallbackReport = null;
        if (request.AllowComputerRoomFallback && includeWeekCoverage && finalUnplaced.Count > 0)
        {
            var left = Math.Clamp(solverSeconds * 1000 - qualityWatch.ElapsedMilliseconds, 0, 5000);
            var filled = ComputerRoomFallback.Fill(prepared, finalPlaced.ToArray(), TimeSpan.FromMilliseconds(left), ct);
            fallbackReport = filled.Report;
            finalPlaced = filled.Lessons.ToList();
            finalUnplaced = UnplacedAfterLimit(workloads, assigned, finalPlaced, finalUnplaced);
            if (fallbackReport.Placed > 0) finalWarnings.Add(ComputerRoomFallback.Warning);
            if (fallbackReport.LimitReached) finalWarnings.Add("Резервный проход остановлен по пределу поиска; не все варианты проверены.");
        }
        ScheduleQualityReport? qualityReport = null;
        if (request.BalanceStudentDay && includeWeekCoverage && finalPlaced.Count > 0)
        {
            var remaining = Math.Max(0, Math.Min(5000, solverSeconds * 1000 - qualityWatch.ElapsedMilliseconds));
            var balanced = StudentScheduleQuality.Improve(prepared, finalPlaced.ToArray(), TimeSpan.FromMilliseconds(remaining), ct);
            finalPlaced = balanced.Lessons.ToList();
            qualityReport = balanced.Report;
            if (qualityReport.Moves > 0) checkpoint?.Invoke(new(balanced.Lessons, finalWarnings.ToArray()));
        }
        if (includeWeekCoverage)
        {
            finalPlaced = RoomTypePreference.Improve(prepared, finalPlaced, ct).ToList();
            finalWarnings.Remove(RoomTypePreference.Warning);
            if (finalPlaced.Any(l => l.RoomTypeMismatch)) finalWarnings.Add(RoomTypePreference.Warning);
        }
        progress?.Invoke(new("saving", Placed: finalPlaced.Count));
        finalUnplaced = DescribeUnplacedWeeks(prepared, finalPlaced, finalUnplaced).ToList();
        var weekCoverage = includeWeekCoverage ? CalculationWeekCoverage.Build(prepared, finalPlaced, finalUnplaced, ct) : [];
        var snapshot = new WorkloadCalculationSnapshot(calendar.Id, calendar.Version, workloads.Select(w => new WorkloadVersion(w.Id, w.Version)).ToArray(), finalPlaced.ToArray(), finalUnplaced.ToArray(), finalWarnings.ToArray(), workloads.ToDictionary(w => w.Id, w => assigned.GetValueOrDefault(w.Id)));
        return new(snapshot, new { calculationId, searchMethod, spreadAcrossDays = request.SpreadAcrossDays, spreadGroupDays = request.SpreadGroupDays, minimizeGroupGaps = request.MinimizeGroupGaps, preferEarlier = request.PreferEarlier, allowUnverifiedCapacity = request.AllowUnverifiedCapacity,
            fallbackReport, qualityReport, searchReport = new { attempted = searchAttempted, limitReached = searchLimitReached, diagnostics, initialPlaced, resultPlaced = finalPlaced.Count,
                initialNewDays, resultNewDays = request.SpreadAcrossDays ? SpreadScore(finalPlaced) : (int?)null,
                initialGroupDays, resultGroupDays = request.SpreadGroupDays ? GroupDays(finalPlaced) : (int?)null,
                initialGaps, resultGaps = request.MinimizeGroupGaps ? GapScore(finalPlaced) : (int?)null,
                initialStartMinutes, resultStartMinutes = request.PreferEarlier ? StartMinutes(finalPlaced) : (int?)null }, calendarId = calendar.Id, calendarVersion = calendar.Version, workloadVersions = snapshot.WorkloadVersions, placed = finalPlaced, unplaced = finalUnplaced, weekCoverage, warnings = finalWarnings,
            alreadyScheduled = workloads.Select(w => new { workloadId = w.Id, count = assigned.GetValueOrDefault(w.Id), target = w.Input.LessonCount }),
            notice = "Предварительный расчёт без гарантии оптимума; при неполном результате применяется ограниченный решатель CP-SAT. Вместимость подгрупп проверяется по численности полных групп. Результат не публикуется; полный результат можно отдельно сохранить в черновик." });
    }

    public async Task<IResult> Apply(Guid id, HttpContext http, CancellationToken ct)
    {
        var data = await catalog.ReadAsync(http, ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        WorkloadCalculationSnapshot snapshot;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,applied FROM workload_calculations WHERE id=$1 AND NOT (payload ? 'partialDraftId') FOR UPDATE", connection, tx))
        {
            cmd.Parameters.AddWithValue(id);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetBoolean(1)) return Results.Conflict(new { message = "Результат уже сохранён в черновик." });
            snapshot = JsonSerializer.Deserialize<WorkloadCalculationSnapshot>(reader.GetString(0), Json)!;
        }
        if (snapshot.Unplaced.Length > 0 || snapshot.Placed.Length == 0)
            return Results.Conflict(new { message = "Нельзя сохранить частичный или пустой результат. Исправьте условия и выполните расчёт снова." });
        if (snapshot.Placed.Any(lesson => lesson.CapacityUnchecked))
            return Results.Conflict(new { message = "Нельзя сохранить пары с непроверенной вместимостью. Уточните справочники и выполните расчёт снова." });
        await using (var cmd = new NpgsqlCommand("SELECT version FROM planning_calendars WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(snapshot.CalendarId);
            if (await cmd.ExecuteScalarAsync(ct) is not int version || version != snapshot.CalendarVersion)
                return Results.Conflict(new { message = "Календарь изменился. Выполните расчёт снова." });
        }
        var workloads = new Dictionary<int, (int Version, WorkloadInput Input)>();
        await using (var cmd = new NpgsqlCommand("SELECT id,version,payload::text FROM planning_workload WHERE id=ANY($1)", connection, tx))
        {
            cmd.Parameters.AddWithValue(snapshot.WorkloadVersions.Select(w => w.Id).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            { var item = JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(2), Json)!; workloads.Add(reader.GetInt32(0), (reader.GetInt32(1), item)); }
            if (snapshot.WorkloadVersions.Any(w => !workloads.TryGetValue(w.Id, out var v) || v.Version != w.Version))
                return Results.Conflict(new { message = "Учебная нагрузка изменилась. Выполните расчёт снова." });
        }
        var assigned = await AssignedCounts(connection, tx, snapshot.WorkloadVersions.Select(w => w.Id).ToArray(), ct);
        if (snapshot.AssignedCounts is null || snapshot.WorkloadVersions.Any(w => !snapshot.AssignedCounts.TryGetValue(w.Id, out var expected) || assigned.GetValueOrDefault(w.Id) != expected))
            return Results.Conflict(new { message = "За это время часть нагрузки уже размещена или удалена. Выполните расчёт снова." });
        if (snapshot.Placed.GroupBy(l => l.WorkloadId).Any(g => !workloads.TryGetValue(g.Key, out var source) || assigned.GetValueOrDefault(g.Key) + g.Count() > source.Input.LessonCount))
            return Results.Conflict(new { message = "За это время часть нагрузки уже размещена. Выполните расчёт снова." });
        var weeks = await AssignedWeeks(connection, tx, workloads.Where(w => w.Value.Input.HasWeeklyLimit).Select(w => w.Key).ToArray(), ct);
        foreach (var lesson in snapshot.Placed)
        {
            var key = (lesson.WorkloadId, WeekStart(lesson.Date));
            weeks[key] = weeks.GetValueOrDefault(key) + 1;
        }
        if (weeks.Any(week => week.Value > workloads[week.Key.WorkloadId].Input.WeeklyLimit(week.Key.Week)))
            return Results.Conflict(new { message = "Изменился недельный объём нагрузки. Выполните расчёт снова." });
        var dates = snapshot.Placed.Select(p => p.Date.ToString("yyyy-MM-dd")).Distinct().ToArray();
        var occupied = new OccupancyIndex(await occupancy.Read(connection, tx, data, dates, null, null, ct));
        var blocks = (await UnavailabilityStore.Read(connection, tx, ct)).ToLookup(b => (b.Input.Kind, b.Input.ResourceId));
        var checkedCount = 0;
        var warnings = new HashSet<string>();
        long comparisons = 0;
        foreach (var lesson in snapshot.Placed)
        {
            var teacher = data["teachers"].FirstOrDefault(t => t.Id == lesson.TeacherId);
            var room = data["rooms"].FirstOrDefault(r => r.Id == lesson.RoomId);
            var groups = lesson.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
            if (!data["subjects"].Any(s => s.Id == lesson.SubjectId) || teacher is null || !teacher.SubjectIds.Contains(lesson.SubjectId) || room is null ||
                groups.Any(g => g?.StudentCount is null) || room.Capacity is null || groups.DistinctBy(g => g!.Id).Sum(g => g!.StudentCount!.Value) > room.Capacity ||
                lesson.EquipmentIds.Any(e => !data["equipment"].Any(x => x.Id == e)) || !ComputerRoomFallback.HasAll(room, lesson.EquipmentIds) && (!lesson.ComputerRoomFallback || !ComputerRoomFallback.Allows(room, lesson.EquipmentIds, data["equipment"])))
                return Results.Conflict(new { message = $"Справочники изменились для нагрузки №{lesson.WorkloadId}. Выполните расчёт снова." });
            var input = new StudyFlow.Shared.LessonInput(lesson.Participants[0].GroupId, lesson.TeacherId, lesson.SubjectId, lesson.RoomId, lesson.Date, lesson.StartsAt, lesson.EndsAt, lesson.EquipmentIds);
            var relevantBlocks = blocks[("teachers", lesson.TeacherId)].Concat(blocks[("rooms", lesson.RoomId)])
                .Concat(lesson.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)])).ToArray();
            if (UnavailabilityStore.Conflict(input, relevantBlocks, lesson.Participants) is {} blocked) return Results.Conflict(new { message = $"Нагрузка №{lesson.WorkloadId}: {blocked}" });
            var candidate = ToOccupancy("результат расчёта", checkedCount + 1, lesson);
            var neighbours = occupied.Neighbours(candidate);
            comparisons += neighbours.Length + relevantBlocks.Length;
            if (comparisons > 5000000) return Results.Conflict(new { message = "Слишком много проверок занятости. Сократите набор нагрузки и выполните расчёт снова." });
            var result = ScheduleOccupancy.Validate(candidate, null, neighbours);
            if (result.Error is {} error) return Results.Conflict(new { message = $"Нагрузка №{lesson.WorkloadId}: {error}" });
            warnings.UnionWith(result.Warnings);
            occupied.Add(candidate); checkedCount++;
        }
        var draftId = Guid.NewGuid();
        await using (var cmd = new NpgsqlCommand("INSERT INTO generated_drafts(id,calculation_id,payload) VALUES ($1,$2,$3)", connection, tx))
        {
            cmd.Parameters.AddWithValue(draftId); cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(snapshot.Placed, Json));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var cmd = new NpgsqlCommand("UPDATE workload_calculations SET applied=true WHERE id=$1", connection, tx))
        { cmd.Parameters.AddWithValue(id); await cmd.ExecuteNonQueryAsync(ct); }
        await tx.CommitAsync(ct);
        return Results.Ok(new { id = draftId, lessons = snapshot.Placed.Length, warnings = warnings.ToArray(), message = "Результат сохранён в отдельный черновик. Публикация не выполнялась." });
    }
    internal static string Origin(Guid draft, CalculatedLesson lesson) => $"generated:{draft}:{lesson.WorkloadId}:{lesson.Number}";
    internal static OccupiedLesson ToOccupancy(string area, int id, CalculatedLesson lesson, string? origin = null) =>
        new(area, id, lesson.Date.ToString("yyyy-MM-dd"), lesson.StartsAt.ToString("HH:mm"), lesson.EndsAt.ToString("HH:mm"),
            lesson.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{lesson.TeacherId}"], [$"rooms:id:{lesson.RoomId}"], OriginKey: origin);

    public async Task<IResult> Drafts(CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT d.id,d.created_at,d.payload::text,d.version,d.removed_payload::text,(c.payload->>'calendarId')::int FROM generated_drafts d JOIN workload_calculations c ON c.id=d.calculation_id ORDER BY d.created_at DESC");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var drafts = new List<object>();
        while (await reader.ReadAsync(ct)) drafts.Add(new { id = reader.GetGuid(0), createdAt = reader.GetDateTime(1), lessons = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(2), Json)!, version = reader.GetInt32(3), removedLessons = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(4), Json)!, calendarId = reader.GetInt32(5) });
        return Results.Ok(drafts);
    }
    public async Task<IResult> ChangeRemoval(Guid draftId, int workloadId, int number, int version, bool restore, HttpContext http, CancellationToken ct)
    {
        var data = restore ? await catalog.ReadAsync(http, ct) : null;
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        CalculatedLesson[] active, removed; Guid calculationId;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,removed_payload::text,version,calculation_id FROM generated_drafts WHERE id=$1 FOR UPDATE", connection, tx))
        {
            cmd.Parameters.AddWithValue(draftId); await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetInt32(2) != version) return Results.Conflict(new { message = "Черновик изменился. Обновите список." });
            active = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(0), Json)!;
            removed = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(1), Json)!; calculationId = reader.GetGuid(3);
        }
        var selected = (restore ? removed : active).SingleOrDefault(l => l.WorkloadId == workloadId && l.Number == number);
        if (selected is null) return Results.NotFound();
        var warnings = Array.Empty<string>();
        if (restore)
        {
            WorkloadCalculationSnapshot snapshot;
            await using (var cmd = new NpgsqlCommand("SELECT payload::text FROM workload_calculations WHERE id=$1", connection, tx))
            { cmd.Parameters.AddWithValue(calculationId); snapshot = JsonSerializer.Deserialize<WorkloadCalculationSnapshot>((string)(await cmd.ExecuteScalarAsync(ct))!, Json)!; }
            await using (var cmd = new NpgsqlCommand("SELECT version FROM planning_calendars WHERE id=$1", connection, tx))
            { cmd.Parameters.AddWithValue(snapshot.CalendarId); if (await cmd.ExecuteScalarAsync(ct) is not int current || current != snapshot.CalendarVersion) return Results.Conflict(new { message = "Исходный календарь изменился или удалён. Выполните новый расчёт." }); }
            WorkloadInput workload;
            await using (var cmd = new NpgsqlCommand("SELECT version,payload::text FROM planning_workload WHERE id=$1", connection, tx))
            {
                cmd.Parameters.AddWithValue(workloadId); await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetInt32(0) != snapshot.WorkloadVersions.Single(w => w.Id == workloadId).Version) return Results.Conflict(new { message = "Исходная нагрузка изменилась или удалена. Выполните новый расчёт." });
                workload = JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(1), Json)!;
            }
            if ((await AssignedCounts(connection, tx, [workloadId], ct)).GetValueOrDefault(workloadId) >= workload.LessonCount)
                return Results.Conflict(new { message = "Заданный объём нагрузки уже размещён. Удалите лишнее занятие перед восстановлением." });
            if (workload.WeeklyLimit(WeekStart(selected.Date)) is {} max && (await AssignedWeeks(connection, tx, [workloadId], ct)).GetValueOrDefault((workloadId, WeekStart(selected.Date))) >= max)
                return Results.Conflict(new { message = "Для этой нагрузки уже достигнут максимум занятий в неделю." });
            if (GeneratedPublisher.Validate(selected, data!) is {} invalid) return Results.Conflict(new { message = invalid });
            var input = new StudyFlow.Shared.LessonInput(selected.Participants[0].GroupId, selected.TeacherId, selected.SubjectId, selected.RoomId, selected.Date, selected.StartsAt, selected.EndsAt, selected.EquipmentIds);
            if (UnavailabilityStore.Conflict(input, await UnavailabilityStore.Read(connection, tx, ct, selected.Date), selected.Participants) is {} blocked) return Results.Conflict(new { message = blocked });
            var origin = Origin(draftId, selected);
            var candidate = ToOccupancy("восстанавливаемая пара", selected.Number, selected, origin);
            var occupied = await occupancy.Read(connection, tx, data!, [selected.Date.ToString("yyyy-MM-dd")], null, null, ct);
            var result = ScheduleOccupancy.Validate(candidate, null, occupied.Where(x => x.OriginKey != origin));
            if (result.Error is {} conflict) return Results.Conflict(new { message = conflict });
            warnings = result.Warnings;
            active = active.Append(selected).ToArray(); removed = removed.Where(l => l != selected).ToArray();
        }
        else { active = active.Where(l => l != selected).ToArray(); removed = removed.Append(selected).ToArray(); }
        await using (var cmd = new NpgsqlCommand("UPDATE generated_drafts SET payload=$1,removed_payload=$2,version=version+1 WHERE id=$3", connection, tx))
        {
            cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(active, Json)); cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(removed, Json)); cmd.Parameters.AddWithValue(draftId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { version = version + 1, warnings });
    }
    public async Task<IResult> EditLesson(Guid draftId, int workloadId, int number, GeneratedLessonChange change, HttpContext http, CancellationToken ct)
    {
        if (change.Date.Year is < 2000 or > 2100 || change.StartsAt >= change.EndsAt || change.StartsAt.Second != 0 || change.EndsAt.Second != 0 ||
            change.StartsAt.Ticks % TimeSpan.TicksPerMinute != 0 || change.EndsAt.Ticks % TimeSpan.TicksPerMinute != 0 || change.TeacherId <= 0 || change.RoomId <= 0)
            return Results.BadRequest(new { message = "Укажите дату, время с точностью до минуты, преподавателя и аудиторию." });
        var data = await catalog.ReadAsync(http, ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        CalculatedLesson[] lessons; Guid calculationId;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,version,calculation_id FROM generated_drafts WHERE id=$1 FOR UPDATE", connection, tx))
        {
            cmd.Parameters.AddWithValue(draftId); await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetInt32(1) != change.Version) return Results.Conflict(new { message = "Черновик изменился. Обновите список." });
            lessons = JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(0), Json)!; calculationId = reader.GetGuid(2);
        }
        var original = lessons.SingleOrDefault(l => l.WorkloadId == workloadId && l.Number == number);
        if (original is null) return Results.NotFound();
        WorkloadCalculationSnapshot sourceSnapshot;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text FROM workload_calculations WHERE id=$1", connection, tx))
        { cmd.Parameters.AddWithValue(calculationId); sourceSnapshot = JsonSerializer.Deserialize<WorkloadCalculationSnapshot>((string)(await cmd.ExecuteScalarAsync(ct))!, Json)!; }
        var sourceVersion = sourceSnapshot.WorkloadVersions.Single(w => w.Id == workloadId).Version;
        WorkloadInput workload;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,version FROM planning_workload WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(workloadId); await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetInt32(1) != sourceVersion) return Results.Conflict(new { message = "Исходная нагрузка изменилась или удалена. Выполните новый расчёт." });
            workload = JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(0), Json)!;
        }
        CalendarInput calendar;
        await using (var cmd = new NpgsqlCommand("SELECT payload::text,version FROM planning_calendars WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(sourceSnapshot.CalendarId); await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || reader.GetInt32(1) != sourceSnapshot.CalendarVersion) return Results.Conflict(new { message = "Исходный календарь изменился или удалён. Выполните новый расчёт." });
            calendar = JsonSerializer.Deserialize<CalendarInput>(reader.GetString(0), Json)!;
        }
        var move = change.CheckOnly || change.ConfirmConflicts;
        if ((change.EndsAt - change.StartsAt).TotalMinutes != workload.DurationMinutes || !workload.TeacherIds.Contains(change.TeacherId) ||
            move && (change.TeacherId != original.TeacherId || change.RoomId != original.RoomId))
            return Results.Conflict(new { message = "При переносе нельзя менять длительность пары, преподавателя или аудиторию." });
        var conflicts = new List<string>();
        var weekday = change.Date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)change.Date.DayOfWeek;
        if (change.Date < calendar.From || change.Date > calendar.To || change.Date < workload.From || change.Date > workload.To)
            conflicts.Add("Дата вне срока календаря или нагрузки.");
        if (calendar.ExcludedDates.Contains(change.Date)) conflicts.Add("Этот день исключён из учебного календаря.");
        if (!CalendarStore.AllowsWeek(calendar, workload, change.Date)) conflicts.Add("Эта учебная неделя не подходит для пары.");
        if (!calendar.Slots.Any(s => s.Weekday == weekday && s.StartsAt <= change.StartsAt && s.EndsAt >= change.EndsAt))
            conflicts.Add("Пара выходит за разрешённое время учебного дня.");
        if (workload.WeeklyLimit(WeekStart(change.Date)) is {} maximum)
        {
            var week = WeekStart(change.Date);
            var count = (await AssignedWeeks(connection, tx, [workloadId], ct)).GetValueOrDefault((workloadId, week));
            if (WeekStart(original.Date) == week) count--;
            if (count >= maximum) conflicts.Add("Для этой нагрузки уже достигнут максимум занятий в неделю.");
        }
        var updated = original with { Date = change.Date, StartsAt = change.StartsAt, EndsAt = change.EndsAt, TeacherId = change.TeacherId,
            RoomId = change.RoomId, WeekLabel = CalendarStore.WeekLabel(calendar, change.Date), ManualMoveWarnings = null,
            RoomTypeMismatch = RoomTypePreference.Mismatch(RoomTypePreference.For(original.Kind,
                data["subjects"].FirstOrDefault(s => s.Id == original.SubjectId)?.Name),
                data["rooms"].FirstOrDefault(r => r.Id == change.RoomId)?.RoomType),
            ComputerRoomFallback = original.ComputerRoomFallback && data["rooms"].Any(r => r.Id == change.RoomId && ComputerRoomFallback.Allows(r, original.EquipmentIds, data["equipment"])) };
        if (GeneratedPublisher.Validate(updated, data) is {} invalid) return Results.Conflict(new { message = invalid });
        var input = new StudyFlow.Shared.LessonInput(updated.Participants[0].GroupId, updated.TeacherId, updated.SubjectId, updated.RoomId, updated.Date, updated.StartsAt, updated.EndsAt, updated.EquipmentIds);
        if (UnavailabilityStore.Conflict(input, await UnavailabilityStore.Read(connection, tx, ct, updated.Date), updated.Participants) is {} blocked) conflicts.Add(blocked);
        var origin = Origin(draftId, updated);
        var candidate = ToOccupancy("изменяемое занятие", number, updated, origin);
        var before = ToOccupancy("изменяемое занятие", number, original, origin);
        var occupied = await occupancy.Read(connection, tx, data, [updated.Date.ToString("yyyy-MM-dd"), original.Date.ToString("yyyy-MM-dd")], null, null, ct);
        var result = ScheduleOccupancy.Validate(candidate, move ? null : before, occupied.Where(x => x.OriginKey != origin));
        if (result.Error is {} conflict) conflicts.Add(conflict);
        var moveWarnings = updated.RoomTypeMismatch ? result.Warnings.Append(RoomTypePreference.Warning).ToArray() : result.Warnings;
        if (change.CheckOnly) return Results.Ok(new { conflicts, warnings = moveWarnings });
        if (conflicts.Count > 0 && !change.ConfirmConflicts)
            return Results.Conflict(new { message = string.Join(" ", conflicts) });
        if (conflicts.Count > 0) updated = updated with { ManualMoveWarnings = conflicts.ToArray() };
        var changed = lessons.Select(l => l.WorkloadId == workloadId && l.Number == number ? updated : l).ToArray();
        await using (var cmd = new NpgsqlCommand("UPDATE generated_drafts SET payload=$1,version=version+1 WHERE id=$2", connection, tx))
        { cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(changed, Json)); cmd.Parameters.AddWithValue(draftId); await cmd.ExecuteNonQueryAsync(ct); }
        await tx.CommitAsync(ct);
        return Results.Ok(new { version = change.Version + 1, lesson = updated, warnings = moveWarnings });
    }
    public async Task<IResult> DeleteDraft(Guid id, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        var current = await published.Read(ct,connection,tx);
        var prefix = $"generated:{id}:";
        if (current.Lessons.Any(l => l.OriginKey?.StartsWith(prefix, StringComparison.Ordinal) == true))
            return Results.Conflict(new { message = "Занятия черновика опубликованы. Сначала опубликуйте их удаление." });
        await using (var check = new NpgsqlCommand("SELECT payload::text FROM publications WHERE revision>$1", connection, tx))
        {
            check.Parameters.AddWithValue(current.Revision);
            await using var reader = await check.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var pending = JsonSerializer.Deserialize<StudyFlow.Shared.ScheduleSnapshot>(reader.GetString(0), Json)!;
                if ((pending.BaseRevision is null || pending.BaseRevision == current.Revision) && pending.Lessons.Any(l => l.OriginKey?.StartsWith(prefix, StringComparison.Ordinal) == true))
                    return Results.Conflict(new { message = "Версия с занятиями черновика ожидает доставки. Удаление пока невозможно." });
            }
        }
        await using var cmd = new NpgsqlCommand("DELETE FROM generated_drafts WHERE id=$1", connection, tx);
        cmd.Parameters.AddWithValue(id);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return Results.NotFound();
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }
}
