using StudyFlow.Shared;

static class ScheduleCompaction
{
    private const int CandidateLimit = 50_000;
    private sealed record Day((DateOnly Date, TimeOnly Start, TimeOnly End)[] Slots, GroupGapContext Gaps)
    {
        public Dictionary<int, CalculatedLesson> Lessons { get; } = [];
        public Dictionary<int, OccupiedLesson> Occupancy { get; } = [];
        public int Windows { get; set; }
    }

    internal static (CalculatedLesson[] Lessons, int Moves) Compact(PreparedCalculation input, CalculatedLesson[] initial,
        CancellationToken ct)
    {
        var slots = input.Slots.Select(slot => (slot.Date, slot.Start, slot.End)).ToArray();
        var gaps = GroupGapEvaluation.Prepare(slots, input.Occupied, input.Workloads.SelectMany(w => w.Input.Participants), ct);
        var existingGaps = gaps.Existing.ToLookup(entry => entry.Date);
        var days = slots.GroupBy(slot => slot.Date).ToDictionary(day => day.Key,
            day => new Day(day.ToArray(), new(gaps.Subgroups, existingGaps[day.Key].ToHashSet())));
        var external = new OccupancyIndex(input.Occupied);
        var blocks = input.Blocks.ToLookup(block => (block.Input.Kind, block.Input.ResourceId));
        var byWeek = input.Slots.OrderBy(slot => slot.Date).ThenBy(slot => slot.Start)
            .ToLookup(slot => WorkloadCalculation.WeekStart(slot.Date));
        var workloads = input.Workloads.ToDictionary(w => w.Id, w => w.Input);
        var assignedDays = input.AssignedDays.Select(row => (row.WorkloadId, row.Date)).ToHashSet();
        var workloadDays = new Dictionary<(int WorkloadId, DateOnly Date), int>();
        var groupDays = new Dictionary<(int GroupId, DateOnly Date), int>();
        var result = initial.ToArray();
        var participants = result.Select(lesson => lesson.Participants.Select(p => p.GroupId).Distinct().ToArray()).ToArray();

        for (var i = 0; i < result.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var lesson = result[i];
            days[lesson.Date].Lessons.Add(i, lesson);
            days[lesson.Date].Occupancy.Add(i, WorkloadCalculation.ToOccupancy("уплотнение расчёта", i + 1, lesson));
            UpdateDays(lesson, participants[i], 1);
        }
        foreach (var day in days.Values) day.Windows = Windows(day, day.Lessons.Values);
        var moves = 0;
        var candidates = 0;
        var calendar = input.Calendar.Input;
        var excludedDates = calendar.ExcludedDates.ToHashSet();
        var moveOrder = Enumerable.Range(0, result.Length)
            .OrderByDescending(i => participants[i].Any(group => groupDays[(group, result[i].Date)] == 1)).ToArray();
        foreach (var index in moveOrder)
        {
            if (ct.IsCancellationRequested) break;
            var lesson = result[index];
            var workload = workloads[lesson.WorkloadId];
            var groups = participants[index];
            var sourceDay = days[lesson.Date];
            var sourceKey = (lesson.WorkloadId, lesson.Date);
            var losesWorkloadDay = workloadDays[sourceKey] == 1 && !assignedDays.Contains(sourceKey);
            int? sourceWithoutLesson = null;
            var relevantBlocks = blocks[("teachers", lesson.TeacherId)].Concat(blocks[("rooms", lesson.RoomId)])
                .Concat(groups.SelectMany(group => blocks[("groups", group)])).ToArray();
            foreach (var slot in byWeek[WorkloadCalculation.WeekStart(lesson.Date)])
            {
                if (ct.IsCancellationRequested || candidates++ >= CandidateLimit) return (result, moves);
                if (slot.Date == lesson.Date || slot.Date < workload.From || slot.Date > workload.To ||
                    slot.Date < calendar.From || slot.Date > calendar.To || excludedDates.Contains(slot.Date) ||
                    !CalendarStore.AllowsWeek(calendar, workload, slot.Date) ||
                    slot.End - slot.Start < TimeSpan.FromMinutes(workload.DurationMinutes) ||
                    input.Request.PreferEarlier && slot.Start > lesson.StartsAt)
                    continue;
                var targetKey = (lesson.WorkloadId, slot.Date);
                if (input.Request.SpreadAcrossDays && losesWorkloadDay &&
                    (workloadDays.ContainsKey(targetKey) || assignedDays.Contains(targetKey))) continue;
                var singletonDelta = 0;
                foreach (var group in groups)
                {
                    var before = groupDays[(group, lesson.Date)];
                    var after = groupDays.GetValueOrDefault((group, slot.Date));
                    singletonDelta += IsSingle(before - 1) - IsSingle(before) + IsSingle(after + 1) - IsSingle(after);
                }
                if (singletonDelta >= 0) continue;
                var end = slot.Start.AddMinutes(workload.DurationMinutes);
                var manual = new LessonInput(groups[0], lesson.TeacherId, lesson.SubjectId, lesson.RoomId, slot.Date, slot.Start, end, lesson.EquipmentIds);
                if (UnavailabilityStore.Conflict(manual, relevantBlocks, lesson.Participants) is not null) continue;
                var moved = lesson with { Date = slot.Date, StartsAt = slot.Start, EndsAt = end, WeekLabel = CalendarStore.WeekLabel(calendar, slot.Date) };
                var occupancy = WorkloadCalculation.ToOccupancy("уплотнение расчёта", index + 1, moved);
                var targetDay = days[slot.Date];
                var validation = ScheduleOccupancy.Validate(occupancy, null, external.Neighbours(occupancy).Concat(targetDay.Occupancy.Values));
                if (validation.Error is not null || validation.Warnings.Length > 0) continue;
                sourceWithoutLesson ??= Windows(sourceDay, sourceDay.Lessons.Where(row => row.Key != index).Select(row => row.Value));
                var targetWithLesson = Windows(targetDay, targetDay.Lessons.Values.Append(moved));
                if (sourceWithoutLesson.Value + targetWithLesson > sourceDay.Windows + targetDay.Windows) continue;

                sourceDay.Lessons.Remove(index);
                sourceDay.Occupancy.Remove(index);
                sourceDay.Windows = sourceWithoutLesson.Value;
                targetDay.Lessons.Add(index, moved);
                targetDay.Occupancy.Add(index, occupancy);
                targetDay.Windows = targetWithLesson;
                UpdateDays(lesson, groups, -1);
                UpdateDays(moved, groups, 1);
                result[index] = moved;
                moves++;
                break;
            }
        }
        return (result, moves);

        void UpdateDays(CalculatedLesson lesson, int[] groups, int change)
        {
            var key = (lesson.WorkloadId, lesson.Date);
            var count = workloadDays.GetValueOrDefault(key) + change;
            if (count == 0) workloadDays.Remove(key);
            else workloadDays[key] = count;
            foreach (var group in groups)
            {
                var groupKey = (group, lesson.Date);
                groupDays[groupKey] = groupDays.GetValueOrDefault(groupKey) + change;
            }
        }
        int Windows(Day day, IEnumerable<CalculatedLesson> lessons) => GroupGapEvaluation.Count(day.Slots, day.Gaps, lessons);
        static int IsSingle(int count) => count == 1 ? 1 : 0;
    }
}
