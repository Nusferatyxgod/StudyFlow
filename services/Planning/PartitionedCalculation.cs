using System.Diagnostics;
using System.Text.Json;

// Ограниченное согласование частей. Вне текущей части все найденные пары фиксированы.
// Замена части становится видимой только после объединения с целостным общим вариантом.
static class PartitionedCalculation
{
    private record Quota(int WorkloadId, int Count);

    internal static ComputedCalculation Calculate(PreparedCalculation input, Guid id, CancellationToken ct,
        Action<CalculationProgress>? progress = null, int solverSeconds = 60,
        CalculationCheckpoint? resume = null, Action<CalculationCheckpoint>? checkpoint = null)
    {
        var remainingTotal = input.Workloads.Sum(w => w.Input.LessonCount - input.Assigned.GetValueOrDefault(w.Id));
        if (input.Workloads.Length <= 50 && remainingTotal <= 200)
            return WorkloadCalculation.Calculate(input, id, ct, progress, solverSeconds, resume, checkpoint);
        ct.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var strictSeconds = input.Request.AllowComputerRoomFallback ? Math.Max(1, solverSeconds - Math.Clamp(solverSeconds / 4, 1, 5)) : solverSeconds;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(0, strictSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var original = input.Workloads.ToDictionary(w => w.Id);
        var current = Normalize((resume?.Lessons ?? []).Where(l => !l.ComputerRoomFallback));
        if (current.GroupBy(l => l.WorkloadId).Any(g => !original.TryGetValue(g.Key, out var workload) ||
            g.Count() > workload.Input.LessonCount - input.Assigned.GetValueOrDefault(g.Key)))
            throw new InvalidDataException("Контрольная точка не соответствует объёму исходной нагрузки.");
        var initial = current;
        var warnings = (resume?.Warnings ?? []).ToHashSet();
        var parts = 0;
        var repairAttempts = 0;
        var repairImprovements = 0;
        var budgetExhausted = false;
        var kernelLimit = false;
        var order = input.Workloads.OrderBy(w => input.Slots.Count(s => s.Date >= w.Input.From && s.Date <= w.Input.To &&
            CalendarStore.AllowsWeek(input.Calendar.Input, w.Input, s.Date) && (s.End - s.Start).TotalMinutes >= w.Input.DurationMinutes))
            .ThenBy(w => w.Input.TeacherIds.Length).ThenByDescending(w => w.Input.Participants.Length).ThenBy(w => w.Id).ToArray();

        bool Expired() => watch.Elapsed.TotalSeconds >= strictSeconds || deadline.IsCancellationRequested;
        int Remaining(int workloadId) => original[workloadId].Input.LessonCount - input.Assigned.GetValueOrDefault(workloadId) - current.Count(l => l.WorkloadId == workloadId);
        void Accept(CalculatedLesson[] fixedLessons, CalculationCheckpoint candidate)
        {
            var count = fixedLessons.Length + candidate.Lessons.Length;
            if (count < current.Length || count == current.Length &&
                fixedLessons.Count(l => l.CapacityUnchecked) + candidate.Lessons.Count(l => l.CapacityUnchecked) > current.Count(l => l.CapacityUnchecked)) return;
            // Calculate отдаёт последовательность локальных улучшений относительно seed.
            // Равное число пар тоже важно: подтверждённая вместимость и пожелания.
            var next = Normalize(fixedLessons.Concat(candidate.Lessons));
            if (next.SequenceEqual(current)) return;
            current = next;
            warnings.UnionWith(candidate.Warnings);
            checkpoint?.Invoke(new(current, warnings.ToArray()));
        }

        void Run(Quota[] quotas, CalculatedLesson[] removed)
        {
            linked.Token.ThrowIfCancellationRequested();
            var removedKeys = removed.Select(l => (l.WorkloadId, l.Number)).ToHashSet();
            var fixedLessons = current.Where(l => !removedKeys.Contains((l.WorkloadId, l.Number))).ToArray();
            var local = Prepare(input, original, quotas, fixedLessons);
            var seed = removed.Length == 0 ? null : new CalculationCheckpoint(Normalize(removed), warnings.ToArray());
            var secondsLeft = Math.Max(1, (int)Math.Ceiling(strictSeconds - watch.Elapsed.TotalSeconds));
            // Одна сложная часть не получает всё время многосоставной задачи.
            var result = WorkloadCalculation.Calculate(local, id, linked.Token, null, Math.Min(5, secondsLeft), seed,
                candidate => Accept(fixedLessons, candidate), includeWeekCoverage: false);
            Accept(fixedLessons, new(result.Snapshot.Placed, result.Snapshot.Warnings));
            kernelLimit |= JsonSerializer.SerializeToElement(result.Response, CalculationJobs.Json)
                .GetProperty("searchReport").GetProperty("limitReached").GetBoolean();
        }

        try
        {
            var pending = new List<Quota[]>();
            var batch = new List<Quota>();
            var size = 0;
            foreach (var workload in order)
            {
                linked.Token.ThrowIfCancellationRequested();
                var left = Remaining(workload.Id);
                while (left > 0)
                {
                    if (size == 100 || batch.Count == 50) { pending.Add(batch.ToArray()); batch.Clear(); size = 0; }
                    var take = Math.Min(left, 100 - size);
                    batch.Add(new(workload.Id, take)); size += take; left -= take;
                }
            }
            if (batch.Count > 0) pending.Add(batch.ToArray());
            foreach (var quotas in pending)
            {
                ct.ThrowIfCancellationRequested();
                if (Expired()) { budgetExhausted = true; break; }
                progress?.Invoke(new("partition", ++parts, pending.Count, current.Length));
                Run(quotas, []);
            }

            // Пересчитываем ограниченные окрестности общих ресурсов, а не все части сразу.
            // Успешная перестановка может открыть возможность для следующей нагрузки.
            var slotsByDate = input.Slots.ToLookup(s => s.Date);
            var improved = true;
            while (!budgetExhausted && improved && repairAttempts < 64)
            {
                improved = false;
                foreach (var workload in order.Where(w => Remaining(w.Id) > 0))
                {
                    ct.ThrowIfCancellationRequested();
                    if (Expired()) { budgetExhausted = true; break; }
                    if (repairAttempts >= 64) break;
                    var removed = RepairBlockers(input, workload, current, slotsByDate);
                    if (removed.Length == 0) continue;
                    var quotas = removed.GroupBy(l => l.WorkloadId).ToDictionary(g => g.Key, g => g.Count());
                    quotas[workload.Id] = quotas.GetValueOrDefault(workload.Id) + Math.Min(100, Remaining(workload.Id));
                    var before = current.Length;
                    progress?.Invoke(new("partition_repair", ++repairAttempts, 64, current.Length));
                    Run(quotas.OrderBy(x => x.Key).Select(x => new Quota(x.Key, x.Value)).ToArray(), removed);
                    if (current.Length > before) { repairImprovements++; improved = true; }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { budgetExhausted = true; }
        ct.ThrowIfCancellationRequested();
        ComputerFallbackReport? fallbackReport = null;
        if (input.Request.AllowComputerRoomFallback && current.Length < remainingTotal)
        {
            var left = Math.Clamp(solverSeconds * 1000 - watch.ElapsedMilliseconds, 0, 5000);
            var filled = ComputerRoomFallback.Fill(input, current, TimeSpan.FromMilliseconds(left), ct);
            current = Normalize(filled.Lessons);
            fallbackReport = filled.Report;
            if (fallbackReport.Placed > 0) warnings.Add(ComputerRoomFallback.Warning);
            if (fallbackReport.LimitReached) warnings.Add("Резервный проход остановлен по пределу поиска; не все варианты проверены.");
        }
        ScheduleQualityReport? qualityReport = null;
        if (input.Request.BalanceStudentDay && current.Length > 0)
        {
            var remaining = Math.Max(0, Math.Min(5000, solverSeconds * 1000 - watch.ElapsedMilliseconds));
            var balanced = StudentScheduleQuality.Improve(input, current, TimeSpan.FromMilliseconds(remaining), ct);
            current = Normalize(balanced.Lessons);
            qualityReport = balanced.Report;
        }
        budgetExhausted |= Expired();
        current = RoomTypePreference.Improve(input, current, ct);
        warnings.Remove(RoomTypePreference.Warning);
        if (current.Any(l => l.RoomTypeMismatch)) warnings.Add(RoomTypePreference.Warning);
        if (budgetExhausted) warnings.Add(input.Request.AllowComputerRoomFallback
            ? "Достигнут предел времени основного расчёта; оставшееся время выделено на резервные аудитории."
            : "Достигнут общий предел времени расчёта по частям; сохранён целостный найденный вариант. Его можно продолжить.");
        warnings.Add("Расчёт выполнен по частям с ограниченным совместным пересчётом; оптимальность и отсутствие других решений не гарантируются.");
        var counts = current.GroupBy(l => l.WorkloadId).ToDictionary(g => g.Key, g => g.Count());
        var unplaced = WorkloadCalculation.DescribeUnplacedWeeks(input, current, input.Workloads.Select(w => new UnplacedWorkload(w.Id,
            w.Input.LessonCount - input.Assigned.GetValueOrDefault(w.Id) - counts.GetValueOrDefault(w.Id),
            budgetExhausted ? "Общий предел времени достигнут до размещения всей нагрузки." :
                "Ограниченный расчёт по частям не разместил все занятия; это не доказывает отсутствие допустимого решения."))
            .Where(w => w.Count > 0));
        var snapshot = new WorkloadCalculationSnapshot(input.Calendar.Id, input.Calendar.Version,
            input.Workloads.Select(w => new WorkloadVersion(w.Id, w.Version)).ToArray(), current, unplaced, warnings.ToArray(),
            input.Workloads.ToDictionary(w => w.Id, w => input.Assigned.GetValueOrDefault(w.Id)));
        checkpoint?.Invoke(new(current, snapshot.Warnings));
        var partitionReport = new { parts, repairAttempts, repairImprovements, elapsedMs = watch.ElapsedMilliseconds, budgetExhausted };
        return new(snapshot, new {
            calculationId = id, searchMethod = "partitioned", input.Request.SpreadAcrossDays, input.Request.SpreadGroupDays,
            input.Request.MinimizeGroupGaps, input.Request.PreferEarlier, input.Request.AllowUnverifiedCapacity,
            searchReport = new { attempted = parts > 0 || repairAttempts > 0, limitReached = kernelLimit || budgetExhausted,
                diagnostics = (SearchDiagnostics?)null, initialPlaced = initial.Length, resultPlaced = current.Length,
                initialNewDays = (int?)null, resultNewDays = (int?)null, initialGroupDays = (int?)null, resultGroupDays = (int?)null,
                initialGaps = (int?)null, resultGaps = (int?)null, initialStartMinutes = (int?)null, resultStartMinutes = (int?)null },
            fallbackReport, qualityReport, partitionReport, calendarId = snapshot.CalendarId, calendarVersion = snapshot.CalendarVersion,
            workloadVersions = snapshot.WorkloadVersions, placed = snapshot.Placed, unplaced,
            weekCoverage = CalculationWeekCoverage.Build(input, current, unplaced, ct), warnings = snapshot.Warnings,
            alreadyScheduled = input.Workloads.Select(w => new { workloadId = w.Id, count = input.Assigned.GetValueOrDefault(w.Id), target = w.Input.LessonCount }),
            notice = "Расчёт по частям с общей занятостью ресурсов. Полный результат можно отдельно сохранить в черновик после повторной проверки актуальных данных. Публикация не выполняется."
        });
    }

    private static CalculatedLesson[] Normalize(IEnumerable<CalculatedLesson> lessons) => lessons.GroupBy(l => l.WorkloadId)
        .OrderBy(g => g.Key).SelectMany(g => g.OrderBy(l => l.Date).ThenBy(l => l.StartsAt).ThenBy(l => l.TeacherId).ThenBy(l => l.RoomId)
            .Select((lesson, index) => lesson with { Number = index + 1 })).ToArray();

    private static PreparedCalculation Prepare(PreparedCalculation input, Dictionary<int, WorkloadItem> original, Quota[] quotas, CalculatedLesson[] fixedLessons)
    {
        var ids = quotas.Select(q => q.WorkloadId).ToHashSet();
        var relevant = fixedLessons.Where(l => ids.Contains(l.WorkloadId)).ToArray();
        var fixedCounts = relevant.GroupBy(l => l.WorkloadId).ToDictionary(g => g.Key, g => g.Count());
        var assigned = ids.ToDictionary(id => id, id => input.Assigned.GetValueOrDefault(id) + fixedCounts.GetValueOrDefault(id));
        var weeks = input.Weeks.Where(w => ids.Contains(w.WorkloadId)).ToDictionary(w => (w.WorkloadId, w.Week), w => w.Count);
        foreach (var lesson in relevant)
        {
            var key = (lesson.WorkloadId, WorkloadCalculation.WeekStart(lesson.Date));
            weeks[key] = weeks.GetValueOrDefault(key) + 1;
        }
        return input with {
            Request = input.Request with { WorkloadIds = quotas.Select(q => q.WorkloadId).ToArray() },
            Workloads = quotas.Select(q => original[q.WorkloadId] with { Input = original[q.WorkloadId].Input with { LessonCount = assigned[q.WorkloadId] + q.Count } }).ToArray(),
            Assigned = assigned,
            Weeks = weeks.Select(x => new AssignedWeek(x.Key.WorkloadId, x.Key.Week, x.Value)).ToArray(),
            AssignedDays = input.AssignedDays.Where(d => ids.Contains(d.WorkloadId)).Concat(relevant.Select(l => new AssignedDay(l.WorkloadId, l.Date))).Distinct().ToArray(),
            Occupied = input.Occupied.Concat(fixedLessons.Select((l, index) => WorkloadCalculation.ToOccupancy("другая часть расчёта", index + 1, l))).ToArray()
        };
    }

    internal static CalculatedLesson[] RepairBlockers(PreparedCalculation input, WorkloadItem target, CalculatedLesson[] current,
        ILookup<DateOnly, CalculationSlot> slotsByDate)
    {
        var groups = input.Data["groups"].Where(g => target.Input.Participants.Any(p => p.GroupId == g.Id)).ToArray();
        var rooms = input.Data["rooms"].Where(r => CapacityPolicy.Allows(groups, r, input.Request.AllowUnverifiedCapacity, out _) &&
            (target.Input.EquipmentIds.Length == 0 || r.EquipmentKnown && target.Input.EquipmentIds.All(r.EquipmentIds.Contains))).Select(r => r.Id).ToHashSet();
        // Relocating occupied lessons cannot create a missing compatible room or teacher.
        // Leave these workloads to the reserve pass rather than repeating impossible searches.
        if (rooms.Count == 0 || !input.Data["teachers"].Any(t => target.Input.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(target.Input.SubjectId)))
            return [];
        int Score(CalculatedLesson lesson) =>
            (lesson.Participants.Any(p => target.Input.Participants.Any(q => p.GroupId == q.GroupId && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup))) ? 4 : 0) +
            (target.Input.TeacherIds.Contains(lesson.TeacherId) ? 2 : 0) + (rooms.Contains(lesson.RoomId) ? 1 : 0);
        // Ресурс может совпадать, но пара за пределами допустимых интервалов
        // не перекрывает ни одного варианта целевой нагрузки. Оставляем её
        // в резерве для косвенных перестановок, но после прямых блокировок.
        var candidateTimes = new Dictionary<DateOnly, (TimeOnly Start, TimeOnly End)[]>();
        bool OverlapsCandidate(CalculatedLesson lesson)
        {
            if (!candidateTimes.TryGetValue(lesson.Date, out var times))
            {
                times = slotsByDate[lesson.Date]
                    .Where(slot => (slot.End - slot.Start).TotalMinutes >= target.Input.DurationMinutes)
                    .Select(slot => (slot.Start, slot.Start.AddMinutes(target.Input.DurationMinutes))).ToArray();
                candidateTimes.Add(lesson.Date, times);
            }
            return times.Any(time => lesson.StartsAt < time.End && time.Start < lesson.EndsAt);
        }
        var selected = new List<CalculatedLesson>();
        var ids = new HashSet<int> { target.Id };
        foreach (var lesson in current.Where(l => l.Date >= target.Input.From && l.Date <= target.Input.To && CalendarStore.AllowsWeek(input.Calendar.Input, target.Input, l.Date))
            .Select(l => (Lesson: l, Score: Score(l))).Where(x => x.Score > 0)
            .OrderByDescending(x => OverlapsCandidate(x.Lesson)).ThenByDescending(x => x.Score)
            .ThenBy(x => x.Lesson.Date).ThenBy(x => x.Lesson.StartsAt).ThenBy(x => x.Lesson.WorkloadId))
        {
            if (selected.Count == 100) break;
            if (ids.Count == 50 && !ids.Contains(lesson.Lesson.WorkloadId)) continue;
            ids.Add(lesson.Lesson.WorkloadId); selected.Add(lesson.Lesson);
        }
        return selected.ToArray();
    }
}
