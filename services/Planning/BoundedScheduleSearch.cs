using StudyFlow.Shared;
using Google.OrTools.Sat;

record SearchDiagnostics(long EarlyChecks, long CandidatesChecked, long CandidatesAccepted, long ExternalComparisons, string Outcome);
record BoundedSearchResult(bool Found, bool LimitReached, CalculatedLesson[] Lessons, string[] Warnings, SearchDiagnostics Diagnostics);
static class BoundedScheduleSearch
{
    private record Candidate(CalculatedLesson Lesson, string[] Warnings);
    private record Options(WorkloadItem Workload, Candidate[] Candidates);

    public static BoundedSearchResult Find(WorkloadItem[] workloads, Dictionary<int, int> assigned,
        (DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, CalendarInput calendar, Dictionary<string, CatalogItem[]> data,
        ILookup<string, OccupiedLesson> occupied, IReadOnlyList<UnavailabilityItem> blocks,
        Dictionary<(int WorkloadId, DateOnly Week), int> weeks, HashSet<(int WorkloadId, DateOnly Date)> assignedDays, HashSet<(int GroupId, DateOnly Date)> occupiedGroupDays, GroupGapContext gapContext, bool spreadAcrossDays, bool spreadGroupDays, bool minimizeGroupGaps, CancellationToken ct, Action<CalculationProgress>? progress = null, bool preferEarlier = false, bool allowUnverifiedCapacity = false)
    {
        var options = new List<Options>();
        long candidatesChecked = 0, candidatesAccepted = 0, earlyChecks = 0, externalComparisons = 0;
        SearchDiagnostics Report(string outcome) => new(earlyChecks, candidatesChecked, candidatesAccepted, externalComparisons, outcome);
        BoundedSearchResult Empty(string outcome, bool limit = false) => new(false, limit, [], [], Report(outcome));
        var remainingTotal = workloads.Sum(w => (long)Math.Max(0, w.Input.LessonCount - assigned.GetValueOrDefault(w.Id)));
        if (remainingTotal > 200) return Empty("candidate_limit", true);
        var processed = 0;
        foreach (var workload in workloads)
        {
            progress?.Invoke(new("solver_prepare", ++processed, workloads.Length));
            var input = workload.Input;
            var remaining = input.LessonCount - assigned.GetValueOrDefault(workload.Id);
            if (remaining <= 0) continue;
            var groups = input.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
            var teachers = data["teachers"].Where(t => input.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(input.SubjectId)).OrderBy(t => t.Name).ThenBy(t => t.Id).ToArray();
            if (!data["subjects"].Any(s => s.Id == input.SubjectId) || groups.Any(g => g is null) || input.TeacherIds.Length == 0 || teachers.Length != input.TeacherIds.Length ||
                input.EquipmentIds.Any(id => !data["equipment"].Any(e => e.Id == id))) continue;
            var rooms = data["rooms"].Where(r => CapacityPolicy.Allows(groups, r, allowUnverifiedCapacity, out _) && (input.EquipmentIds.Length == 0 || r.EquipmentKnown && input.EquipmentIds.All(r.EquipmentIds.Contains))).OrderBy(r => { CapacityPolicy.Allows(groups, r, allowUnverifiedCapacity, out var uncheckedCapacity); return uncheckedCapacity; }).ThenBy(r => r.Name).ThenBy(r => r.Id).ToArray();
            var candidates = new List<Candidate>();
            var earlyBlocks = blocks.Where(b => b.Input.Kind == "groups" && input.Participants.Any(p => p.GroupId == b.Input.ResourceId) ||
                b.Input.Kind == "teachers" && input.TeacherIds.Contains(b.Input.ResourceId)).ToArray();
            var roomBlocks = blocks.Where(b => b.Input.Kind == "rooms" && rooms.Any(r => r.Id == b.Input.ResourceId)).ToArray();
            foreach (var slot in slots.Where(s => s.Date >= input.From && s.Date <= input.To && CalendarStore.AllowsWeek(calendar, input, s.Date) && (s.End - s.Start).TotalMinutes >= input.DurationMinutes))
            foreach (var teacher in teachers)
            {
                ct.ThrowIfCancellationRequested();
                var end = slot.Start.AddMinutes(input.DurationMinutes);
                var precheck = new LessonInput(input.Participants[0].GroupId, teacher.Id, input.SubjectId, 0, slot.Date, slot.Start, end, input.EquipmentIds);
                externalComparisons += earlyBlocks.Length;
                if (earlyChecks >= 30000) return Empty("early_limit", true);
                earlyChecks++;
                if (externalComparisons > 5000000) return Empty("comparison_limit", true);
                if (UnavailabilityStore.Conflict(precheck, earlyBlocks, input.Participants) is not null) continue;
                var dateKey = slot.Date.ToString("yyyy-MM-dd");
                var earlyCandidate = new OccupiedLesson("предварительный расчёт", 0, dateKey, slot.Start.ToString("HH:mm"), end.ToString("HH:mm"),
                    input.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{teacher.Id}"], []);
                var earlyNeighbours = occupied[dateKey].ToArray();
                externalComparisons += earlyNeighbours.Length;
                if (externalComparisons > 5000000) return Empty("comparison_limit", true);
                if (ScheduleOccupancy.Validate(earlyCandidate, null, earlyNeighbours).Error is not null) continue;
                foreach (var room in rooms)
                {
                ct.ThrowIfCancellationRequested();
                if (candidatesChecked >= 30000) return Empty("candidate_limit", true);
                candidatesChecked++;
                externalComparisons += roomBlocks.Length;
                if (externalComparisons > 5000000) return Empty("comparison_limit", true);
                var manual = precheck with { RoomId = room.Id };
                if (UnavailabilityStore.Conflict(manual, roomBlocks, input.Participants) is not null) continue;
                CapacityPolicy.Allows(groups, room, allowUnverifiedCapacity, out var uncheckedCapacity);
                var lesson = new CalculatedLesson(workload.Id, 0, input.SubjectId, input.Kind, input.Participants, teacher.Id, room.Id, slot.Date, slot.Start, end, input.EquipmentIds, CalendarStore.WeekLabel(calendar, slot.Date), uncheckedCapacity);
                var candidate = WorkloadCalculation.ToOccupancy("предварительный расчёт", 0, lesson);
                var neighbours = occupied[candidate.Date].ToArray();
                externalComparisons += neighbours.Length;
                if (externalComparisons > 5000000) return Empty("comparison_limit", true);
                var checkedCandidate = ScheduleOccupancy.Validate(candidate, null, neighbours);
                if (checkedCandidate.Error is null) { candidates.Add(new(lesson, uncheckedCapacity ? checkedCandidate.Warnings.Append("Некоторые пары имеют непроверенную вместимость: уточните численность групп и вместимость аудиторий и повторите расчёт. Сохранение недоступно.").ToArray() : checkedCandidate.Warnings)); candidatesAccepted++; }
                }
            }
            if (candidates.Count > 0) options.Add(new(workload, candidates.ToArray()));
        }
        if (options.Count == 0) return Empty("no_candidates");
        var model = new CpModel();
        var variables = options.Select((o, i) => o.Candidates.Select((_, j) => model.NewBoolVar($"w{i}_c{j}")).ToArray()).ToArray();
        var teachersById = new Dictionary<int, List<IntervalVar>>();
        var roomsById = new Dictionary<int, List<IntervalVar>>();
        var groupsById = new Dictionary<int, Dictionary<int, List<IntervalVar>>>();
        var occupiedDays = new List<BoolVar>();
        var uncheckedChoices = new List<BoolVar>();
        var groupDayCandidates = new Dictionary<(int Group, DateOnly Date), List<BoolVar>>();
        var gapCandidates = new Dictionary<(int Group, int Subgroup, DateOnly Date, TimeOnly Start), List<BoolVar>>();
        static void Append(Dictionary<int, List<IntervalVar>> target, int id, IntervalVar interval)
        {
            if (!target.TryGetValue(id, out var list)) target[id] = list = [];
            list.Add(interval);
        }
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            model.Add(LinearExpr.Sum(variables[i]) <= option.Workload.Input.LessonCount - assigned.GetValueOrDefault(option.Workload.Id));
            for (var j = 0; j < option.Candidates.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                var lesson = option.Candidates[j].Lesson;
                if (lesson.CapacityUnchecked) uncheckedChoices.Add(variables[i][j]);
                long start = (long)lesson.Date.DayNumber * 1440 + lesson.StartsAt.Hour * 60 + lesson.StartsAt.Minute;
                var interval = model.NewOptionalFixedSizeIntervalVar(start, option.Workload.Input.DurationMinutes, variables[i][j], $"i{i}_{j}");
                Append(teachersById, lesson.TeacherId, interval);
                Append(roomsById, lesson.RoomId, interval);
                if (spreadGroupDays)
                    foreach (var group in lesson.Participants.Select(p => p.GroupId).Distinct().Where(group => !occupiedGroupDays.Contains((group, lesson.Date))))
                    {
                        var key = (group, lesson.Date);
                        if (!groupDayCandidates.TryGetValue(key, out var groupDay)) groupDayCandidates[key] = groupDay = [];
                        groupDay.Add(variables[i][j]);
                    }
                if (minimizeGroupGaps)
                    foreach (var (group, subgroup) in GroupGapEvaluation.Expand(gapContext, lesson.Participants.Select(p => (p.GroupId, p.Subgroup))))
                    {
                        var key = (group, subgroup, lesson.Date, lesson.StartsAt);
                        if (!gapCandidates.TryGetValue(key, out var choices)) gapCandidates[key] = choices = [];
                        choices.Add(variables[i][j]);
                    }
                foreach (var participant in lesson.Participants)
                {
                    if (!groupsById.TryGetValue(participant.GroupId, out var subgroups)) groupsById[participant.GroupId] = subgroups = [];
                    Append(subgroups, participant.Subgroup, interval);
                }
            }
            if (spreadAcrossDays)
            {
                foreach (var date in option.Candidates.Select(c => c.Lesson.Date).Distinct().Where(date => !assignedDays.Contains((option.Workload.Id, date))))
                {
                    var selected = Enumerable.Range(0, option.Candidates.Length)
                        .Where(j => option.Candidates[j].Lesson.Date == date).Select(j => variables[i][j]).ToArray();
                    var used = model.NewBoolVar($"day{i}_{date.DayNumber}");
                    model.Add(LinearExpr.Sum(selected) >= 1).OnlyEnforceIf(used);
                    model.Add(LinearExpr.Sum(selected) == 0).OnlyEnforceIf(used.Not());
                    occupiedDays.Add(used);
                }
            }
            if (option.Workload.Input.MaxPerWeek is {} max)
            {
                foreach (var week in option.Candidates.Select(c => WorkloadCalculation.WeekStart(c.Lesson.Date)).Distinct())
                {
                    var selected = Enumerable.Range(0, option.Candidates.Length)
                        .Where(j => WorkloadCalculation.WeekStart(option.Candidates[j].Lesson.Date) == week)
                        .Select(j => variables[i][j]).ToArray();
                    model.Add(LinearExpr.Sum(selected) <= Math.Max(0, max - weeks.GetValueOrDefault((option.Workload.Id, week))));
                }
            }
        }
        foreach (var intervals in teachersById.Values.Concat(roomsById.Values))
            if (intervals.Count > 1) model.AddNoOverlap(intervals);
        foreach (var subgroups in groupsById.Values)
        {
            var whole = subgroups.GetValueOrDefault(0) ?? [];
            var parts = subgroups.Where(x => x.Key != 0).Select(x => x.Value).ToArray();
            if (parts.Length == 0) { if (whole.Count > 1) model.AddNoOverlap(whole); }
            else foreach (var part in parts)
            {
                var intervals = whole.Concat(part).ToArray();
                if (intervals.Length > 1) model.AddNoOverlap(intervals);
            }
        }
        foreach (var (key, choices) in groupDayCandidates)
        {
            var used = model.NewBoolVar($"group{key.Group}_{key.Date.DayNumber}");
            model.Add(LinearExpr.Sum(choices) >= 1).OnlyEnforceIf(used);
            model.Add(LinearExpr.Sum(choices) == 0).OnlyEnforceIf(used.Not());
            occupiedDays.Add(used);
        }
        var gapTerms = new List<BoolVar>();
        if (minimizeGroupGaps)
        {
            var days = gapCandidates.Keys.Select(k => (k.Group, k.Subgroup, k.Date)).Distinct().ToArray();
            var slotsByDay = slots.ToLookup(s => s.Date);
            foreach (var (group, subgroup, date) in days)
            {
                ct.ThrowIfCancellationRequested();
                var daySlots = slotsByDay[date].OrderBy(s => s.Start).ToArray();
                if (gapTerms.Count + Math.Max(0, daySlots.Length - 2) > 50000) return Empty("gap_limit", true);
                var busySlots = new List<BoolVar>();
                foreach (var slot in daySlots)
                {
                    var key = (group, subgroup, date, slot.Start);
                    var busy = model.NewBoolVar($"busy{group}_{subgroup}_{date.DayNumber}_{slot.Start.Hour}_{slot.Start.Minute}");
                    if (gapContext.Existing.Contains(key)) model.Add(busy == 1);
                    else if (!gapCandidates.TryGetValue(key, out var choices)) model.Add(busy == 0);
                    else
                    {
                        model.Add(LinearExpr.Sum(choices) >= 1).OnlyEnforceIf(busy);
                        model.Add(LinearExpr.Sum(choices) == 0).OnlyEnforceIf(busy.Not());
                    }
                    busySlots.Add(busy);
                }
                for (var k = 1; k + 1 < busySlots.Count; k++)
                {
                    var before = model.NewBoolVar($"before{group}_{subgroup}_{date.DayNumber}_{k}");
                    var after = model.NewBoolVar($"after{group}_{subgroup}_{date.DayNumber}_{k}");
                    model.AddMaxEquality(before, busySlots.Take(k));
                    model.AddMaxEquality(after, busySlots.Skip(k + 1));
                    var gap = model.NewBoolVar($"gap{group}_{subgroup}_{date.DayNumber}_{k}");
                    model.AddBoolAnd([before, after, busySlots[k].Not()]).OnlyEnforceIf(gap);
                    model.AddBoolOr([before.Not(), after.Not(), busySlots[k], gap]);
                    gapTerms.Add(gap);
                }
            }
        }
        var placed = LinearExpr.Sum(variables.SelectMany(x => x));
        // Пары важнее прежних пожеланий; раннее начало служит только разрешением равенства.
        var timeBound = remainingTotal * 1439L;
        var preferenceWeight = preferEarlier ? timeBound + 1 : 1;
        var uncertaintyWeight = (20201L + gapTerms.Count) * preferenceWeight + (preferEarlier ? timeBound : 0);
        var weight = allowUnverifiedCapacity ? (remainingTotal + 1) * uncertaintyWeight : uncertaintyWeight;
        var startCost = preferEarlier ? LinearExpr.Sum(options.SelectMany((option, i) => option.Candidates.Select((candidate, j) =>
            LinearExpr.Term(variables[i][j], candidate.Lesson.StartsAt.Hour * 60 + candidate.Lesson.StartsAt.Minute)))) : LinearExpr.Constant(0);
        model.Maximize(placed * weight - LinearExpr.Sum(uncheckedChoices) * uncertaintyWeight + (LinearExpr.Sum(occupiedDays) - LinearExpr.Sum(gapTerms)) * preferenceWeight -
            startCost);
        var solver = new CpSolver { StringParameters = "max_time_in_seconds:5 num_search_workers:1" };
        using var cancellation = ct.Register(solver.StopSearch);
        progress?.Invoke(new("solver_solve"));
        var status = solver.Solve(model);
        ct.ThrowIfCancellationRequested();
        if (status is not (CpSolverStatus.Optimal or CpSolverStatus.Feasible))
            return status switch
            {
                CpSolverStatus.Unknown => Empty("solver_limit", true),
                CpSolverStatus.ModelInvalid => Empty("model_invalid"),
                _ => Empty("no_solution")
            };
        var chosen = new List<Candidate>();
        for (var i = 0; i < options.Count; i++)
        {
            var number = 0;
            for (var j = 0; j < variables[i].Length; j++)
                if (solver.BooleanValue(variables[i][j]))
                    chosen.Add(options[i].Candidates[j] with { Lesson = options[i].Candidates[j].Lesson with { Number = ++number } });
        }
        return new(true, status == CpSolverStatus.Feasible, chosen.Select(c => c.Lesson).ToArray(), chosen.SelectMany(c => c.Warnings).Distinct().ToArray(), Report(status == CpSolverStatus.Optimal ? "optimal" : "feasible"));
    }
}
