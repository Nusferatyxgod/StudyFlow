using StudyFlow.Shared;
using Google.OrTools.Sat;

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
        // Только небольшой дополнительный поиск: сначала строим проверенные варианты,
        // затем CP-SAT выбирает по одному варианту для каждого занятия.
        var ordered = demands.OrderBy(d => d.Candidates.Length).ThenBy(d => d.Workload.Id).ThenBy(d => d.Number).ToArray();
        var model = new CpModel();
        var variables = ordered.Select((d, i) => d.Candidates.Select((_, j) => model.NewBoolVar($"d{i}_c{j}")).ToArray()).ToArray();
        for (var i = 0; i < ordered.Length; i++) model.AddExactlyOne(variables[i]);
        long comparisons = 0;
        for (var i = 0; i < ordered.Length; i++)
        for (var j = i + 1; j < ordered.Length; j++)
        for (var a = 0; a < ordered[i].Candidates.Length; a++)
        for (var b = 0; b < ordered[j].Candidates.Length; b++)
        {
            ct.ThrowIfCancellationRequested();
            if (++comparisons > 2000000) return Empty(true);
            var left = ordered[i].Candidates[a].Occupancy;
            var right = ordered[j].Candidates[b].Occupancy;
            if (left.Date == right.Date && ScheduleOccupancy.Validate(left, null, [right]).Error is not null)
                model.AddAtMostOne([variables[i][a], variables[j][b]]);
        }
        foreach (var workload in workloads.Where(w => w.Input.MaxPerWeek is not null))
        {
            var indices = Enumerable.Range(0, ordered.Length).Where(i => ordered[i].Workload.Id == workload.Id).ToArray();
            var candidateWeeks = indices.SelectMany(i => ordered[i].Candidates.Select(c => WorkloadCalculation.WeekStart(c.Lesson.Date))).Distinct();
            foreach (var week in candidateWeeks)
            {
                var selected = indices.SelectMany(i => Enumerable.Range(0, ordered[i].Candidates.Length)
                    .Where(j => WorkloadCalculation.WeekStart(ordered[i].Candidates[j].Lesson.Date) == week)
                    .Select(j => variables[i][j])).ToArray();
                var available = workload.Input.MaxPerWeek!.Value - weeks.GetValueOrDefault((workload.Id, week));
                model.Add(LinearExpr.Sum(selected) <= available);
            }
        }
        var solver = new CpSolver { StringParameters = "max_time_in_seconds:5 num_search_workers:1" };
        using var cancellation = ct.Register(solver.StopSearch);
        var status = solver.Solve(model);
        ct.ThrowIfCancellationRequested();
        if (status is not (CpSolverStatus.Optimal or CpSolverStatus.Feasible)) return Empty(status == CpSolverStatus.Unknown);
        var chosen = new List<Candidate>();
        for (var i = 0; i < ordered.Length; i++)
        for (var j = 0; j < variables[i].Length; j++)
            if (solver.BooleanValue(variables[i][j]))
                chosen.Add(ordered[i].Candidates[j] with { Lesson = ordered[i].Candidates[j].Lesson with { Number = ordered[i].Number } });
        return new(true, false, chosen.Select(c => c.Lesson).ToArray(), chosen.SelectMany(c => c.Warnings).Distinct().ToArray());
    }
}
