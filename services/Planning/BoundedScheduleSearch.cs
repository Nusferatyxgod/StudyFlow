using StudyFlow.Shared;

record BoundedSearchResult(bool Found, bool LimitReached, CalculatedLesson[] Lessons, string[] Warnings);
static class BoundedScheduleSearch
{
    private record Candidate(CalculatedLesson Lesson, OccupiedLesson Occupancy, string[] Warnings);
    private record Demand(int Number, WorkloadItem Workload, Candidate[] Candidates);

    public static BoundedSearchResult Find(WorkloadItem[] workloads, Dictionary<int, int> assigned,
        (DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, CalendarInput calendar, Dictionary<string, CatalogItem[]> data,
        ILookup<string, OccupiedLesson> occupied, IReadOnlyList<UnavailabilityItem> blocks,
        Dictionary<(int WorkloadId, DateOnly Week), int> weeks, CancellationToken ct)
    {
        BoundedSearchResult Empty(bool limit = false) => new(false, limit, [], []);
        var demands = new List<Demand>();
        long candidatesChecked = 0, externalComparisons = 0;
        foreach (var workload in workloads)
        {
            var input = workload.Input;
            var remaining = input.LessonCount - assigned.GetValueOrDefault(workload.Id);
            if (remaining <= 0) continue;
            var groups = input.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
            var teachers = data["teachers"].Where(t => input.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(input.SubjectId)).OrderBy(t => t.Name).ThenBy(t => t.Id).ToArray();
            if (!data["subjects"].Any(s => s.Id == input.SubjectId) || groups.Any(g => g?.StudentCount is null) || input.TeacherIds.Length == 0 || teachers.Length != input.TeacherIds.Length ||
                input.EquipmentIds.Any(id => !data["equipment"].Any(e => e.Id == id))) return Empty();
            var capacity = groups.DistinctBy(g => g!.Id).Sum(g => g!.StudentCount!.Value);
            var rooms = data["rooms"].Where(r => r.Capacity >= capacity && (input.EquipmentIds.Length == 0 || r.EquipmentKnown && input.EquipmentIds.All(r.EquipmentIds.Contains))).OrderBy(r => r.Name).ThenBy(r => r.Id).ToArray();
            var candidates = new List<Candidate>();
            foreach (var slot in slots.Where(s => s.Date >= input.From && s.Date <= input.To && CalendarStore.AllowsWeek(calendar, input, s.Date) && (s.End - s.Start).TotalMinutes >= input.DurationMinutes))
            foreach (var teacher in teachers)
            foreach (var room in rooms)
            {
                ct.ThrowIfCancellationRequested();
                if (++candidatesChecked > 30000) return Empty(true);
                externalComparisons += blocks.Count;
                if (externalComparisons > 5000000) return Empty(true);
                var end = slot.Start.AddMinutes(input.DurationMinutes);
                var manual = new LessonInput(input.Participants[0].GroupId, teacher.Id, input.SubjectId, room.Id, slot.Date, slot.Start, end, input.EquipmentIds);
                if (UnavailabilityStore.Conflict(manual, blocks, input.Participants) is not null) continue;
                var lesson = new CalculatedLesson(workload.Id, 0, input.SubjectId, input.Kind, input.Participants, teacher.Id, room.Id, slot.Date, slot.Start, end, input.EquipmentIds, CalendarStore.WeekLabel(calendar, slot.Date));
                var candidate = WorkloadCalculation.ToOccupancy("предварительный расчёт", 0, lesson);
                var neighbours = occupied[candidate.Date].ToArray();
                externalComparisons += neighbours.Length;
                if (externalComparisons > 5000000) return Empty(true);
                var checkedCandidate = ScheduleOccupancy.Validate(candidate, null, neighbours);
                if (checkedCandidate.Error is null) candidates.Add(new(lesson, candidate, checkedCandidate.Warnings));
            }
            if (candidates.Count == 0) return Empty();
            for (var number = 1; number <= remaining; number++) demands.Add(new(number, workload, candidates.ToArray()));
        }
        var ordered = demands.OrderBy(d => d.Candidates.Length).ThenBy(d => d.Workload.Id).ThenBy(d => d.Number).ToArray();
        var chosen = new List<Candidate>();
        long visited = 0;
        var limitReached = false;
        bool Search(int index)
        {
            ct.ThrowIfCancellationRequested();
            if (index == ordered.Length) return true;
            var demand = ordered[index];
            foreach (var option in demand.Candidates)
            {
                if (++visited > 50000) { limitReached = true; return false; }
                var week = WorkloadCalculation.WeekStart(option.Lesson.Date);
                if (demand.Workload.Input.MaxPerWeek is {} max && weeks.GetValueOrDefault((demand.Workload.Id, week)) + chosen.Count(c => c.Lesson.WorkloadId == demand.Workload.Id && WorkloadCalculation.WeekStart(c.Lesson.Date) == week) >= max) continue;
                if (ScheduleOccupancy.Validate(option.Occupancy, null, chosen.Where(c => c.Occupancy.Date == option.Occupancy.Date).Select(c => c.Occupancy)).Error is not null) continue;
                chosen.Add(option with { Lesson = option.Lesson with { Number = demand.Number } });
                if (Search(index + 1)) return true;
                chosen.RemoveAt(chosen.Count - 1);
                if (limitReached) return false;
            }
            return false;
        }
        if (!Search(0)) return Empty(limitReached);
        return new(true, false, chosen.Select(c => c.Lesson).ToArray(), chosen.SelectMany(c => c.Warnings).Distinct().ToArray());
    }
}
