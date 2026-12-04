using StudyFlow.Shared;

record WeekCandidate(DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int TeacherId, int RoomId, bool CapacityUnchecked);
record UnavailabilityReference(int Id, int Version);
record WeekRejection(string Kind, int Count, WeekCandidate Example, string Detail, UnavailabilityReference? Restriction);
record WeekSuggestion(WeekCandidate Candidate, string[] Warnings);
record WeekPlacementDiagnosis(int Checked, bool LimitReached, string? SetupIssue, WeekRejection[] Rejections, WeekSuggestion[] Suggestions);

// Проверка вставки одной пары в готовый вариант. Все варианты проверяются независимо.
sealed class CalculationWeekDiagnosis(PreparedCalculation input, IReadOnlyList<CalculatedLesson> placed)
{
    private const int PerWeekLimit = 5_000;
    private const int TotalLimit = 50_000;
    private const long ComparisonLimit = 500_000;
    private readonly OccupancyIndex occupancy = new(input.Occupied.Concat(placed.Select((lesson, index) =>
        WorkloadCalculation.ToOccupancy($"предложенная нагрузка №{lesson.WorkloadId}", index + 1, lesson))));
    private readonly ILookup<(string Kind, int Id), UnavailabilityItem> blocks =
        input.Blocks.ToLookup(block => (block.Input.Kind, block.Input.ResourceId));
    private readonly ILookup<DateOnly, CalculationSlot> slots = input.Slots.OrderBy(slot => slot.Date).ThenBy(slot => slot.Start)
        .ToLookup(slot => WorkloadCalculation.WeekStart(slot.Date));
    private int totalChecks;
    private long comparisons;

    internal WeekPlacementDiagnosis Check(WorkloadInput workload, DateOnly week, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        WeekPlacementDiagnosis Setup(string reason) => new(0, false, reason, [], []);

        var matching = slots[week].Where(slot => slot.Date >= workload.From && slot.Date <= workload.To &&
            CalendarStore.AllowsWeek(input.Calendar.Input, workload, slot.Date) &&
            (slot.End - slot.Start).TotalMinutes >= workload.DurationMinutes).ToArray();
        if (matching.Length == 0) return Setup("В этой неделе нет подходящих интервалов в календаре.");

        if (totalChecks >= TotalLimit || comparisons > ComparisonLimit) return new(0, true, null, [], []);

        var groups = workload.Participants.Select(participant => input.Data["groups"].FirstOrDefault(group => group.Id == participant.GroupId)).ToArray();
        if (groups.Any(group => group is null) || !input.Data["subjects"].Any(subject => subject.Id == workload.SubjectId) ||
            workload.EquipmentIds.Any(id => !input.Data["equipment"].Any(equipment => equipment.Id == id)))
            return Setup("В справочниках отсутствует дисциплина, группа или требуемое оборудование.");

        var teachers = input.Data["teachers"].Where(teacher => workload.TeacherIds.Contains(teacher.Id) &&
            teacher.SubjectIds.Contains(workload.SubjectId)).OrderBy(teacher => teacher.Id).ToArray();
        if (teachers.Length == 0 || teachers.Length != workload.TeacherIds.Length)
            return Setup("Проверьте допустимых преподавателей и их привязку к дисциплине.");

        var equipped = input.Data["rooms"].Where(room => workload.EquipmentIds.Length == 0 ||
            room.EquipmentKnown && workload.EquipmentIds.All(room.EquipmentIds.Contains)).ToArray();
        if (equipped.Length == 0)
            return Setup(workload.EquipmentIds.Length == 0 ? "В справочнике нет аудиторий." : "Нет аудиторий с подтверждённым требуемым оборудованием.");
        var rooms = new List<(int Id, bool Unchecked)>();
        foreach (var room in equipped)
            if (CapacityPolicy.Allows(groups, room, input.Request.AllowUnverifiedCapacity, out var uncheckedCapacity))
                rooms.Add((room.Id, uncheckedCapacity));
        if (rooms.Count == 0) return Setup("Для подходящих по оборудованию аудиторий вместимость недостаточна или не подтверждена.");

        var eligibleRooms = rooms.OrderBy(room => room.Unchecked).ThenBy(room => room.Id).ToArray();
        var groupBlocks = workload.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)]).ToArray();
        var teacherBlocks = teachers.ToDictionary(teacher => teacher.Id, teacher => blocks[("teachers", teacher.Id)].ToArray());
        var roomBlocks = eligibleRooms.ToDictionary(room => room.Id, room => blocks[("rooms", room.Id)].ToArray());
        var participantKeys = workload.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray();
        var rejections = new Dictionary<string, WeekRejection>();
        var suggestions = new List<WeekSuggestion>();
        var suggestedTimes = new HashSet<(DateOnly, TimeOnly)>();
        var count = 0;

        WeekPlacementDiagnosis Result(bool limitReached) => new(count, limitReached, null, rejections.Values.ToArray(), suggestions.ToArray());
        void Reject(string kind, WeekCandidate example, string detail, UnavailabilityItem? block = null)
        {
            rejections[kind] = rejections.TryGetValue(kind, out var previous)
                ? previous with { Count = previous.Count + 1 } : new(kind, 1, example, detail, block is null ? null : new(block.Id, block.Version));
        }

        foreach (var slot in matching)
        {
            foreach (var teacher in teachers)
            foreach (var room in eligibleRooms)
            {
                ct.ThrowIfCancellationRequested();
                comparisons += groupBlocks.Length + teacherBlocks[teacher.Id].Length + roomBlocks[room.Id].Length;
                if (count >= PerWeekLimit || totalChecks >= TotalLimit || comparisons > ComparisonLimit) return Result(true);
                var end = slot.Start.AddMinutes(workload.DurationMinutes);
                var candidate = new WeekCandidate(slot.Date, slot.Start, end, teacher.Id, room.Id, room.Unchecked);
                var manual = new LessonInput(workload.Participants[0].GroupId, teacher.Id, workload.SubjectId, room.Id,
                    slot.Date, slot.Start, end, workload.EquipmentIds);
                if (UnavailabilityStore.BlockingItem(manual, groupBlocks, workload.Participants) is { } groupIssue)
                    Reject("groupUnavailable", candidate, UnavailabilityStore.Describe(groupIssue), groupIssue);
                else if (UnavailabilityStore.BlockingItem(manual, teacherBlocks[teacher.Id], workload.Participants) is { } teacherIssue)
                    Reject("teacherUnavailable", candidate, UnavailabilityStore.Describe(teacherIssue), teacherIssue);
                else if (UnavailabilityStore.BlockingItem(manual, roomBlocks[room.Id], workload.Participants) is { } roomIssue)
                    Reject("roomUnavailable", candidate, UnavailabilityStore.Describe(roomIssue), roomIssue);
                else
                {
                    var proposed = new OccupiedLesson("проверка варианта", 0, slot.Date.ToString("yyyy-MM-dd"),
                        slot.Start.ToString("HH:mm"), end.ToString("HH:mm"), participantKeys, [$"teachers:id:{teacher.Id}"], [$"rooms:id:{room.Id}"]);
                    var neighbours = occupancy.Neighbours(proposed);
                    comparisons += neighbours.Length;
                    if (comparisons > ComparisonLimit) return Result(true);
                    var check = ScheduleOccupancy.Validate(proposed, null, neighbours);
                    if (check.Error is { } conflict) Reject("occupied", candidate, conflict);
                    else if (suggestions.Count < 3 && suggestedTimes.Add((slot.Date, slot.Start)))
                        suggestions.Add(new(candidate, check.Warnings));
                }
                count++;
                totalChecks++;
            }
        }
        return Result(false);
    }
}
