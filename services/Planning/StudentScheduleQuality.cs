using System.Diagnostics;
using StudyFlow.Shared;

record QualityScore(int Penalty, int Late, int Saturdays, int Windows, int Sixth, int BeyondSixth, int WorstDay);
record ScheduleQualityReport(QualityScore Before, QualityScore After, int Moves, int PairedMoves, int CandidatesChecked, long ElapsedMs, bool LimitReached);

static class StudentScheduleQuality
{
    private static readonly TimeOnly LateStart = new(17, 45);
    private record Interval(TimeOnly Start, TimeOnly End, int Index);
    private record DayScore(int Late = 0, int Saturdays = 0, int Windows = 0, int Sixth = 0, int BeyondSixth = 0)
    {
        public int Penalty => 5 * Late + 8 * Saturdays + 2 * Windows + 6 * Sixth + 12 * BeyondSixth;
    }
    private static DayScore Score(DateOnly day, IEnumerable<Interval> intervals)
    {
        var ranges = intervals.OrderBy(x => x.Start).ThenBy(x => x.End).ToArray();
        if (ranges.Length == 0) return new();
        var end = ranges[0].End;
        var windows = 0;
        foreach (var range in ranges.Skip(1))
        {
            if ((range.Start - end).TotalMinutes >= 45 && range.Start >= end) windows++;
            if (range.End > end) end = range.End;
        }
        return new(ranges.Count(x => x.Start >= LateStart), day.DayOfWeek == DayOfWeek.Saturday ? 1 : 0,
            windows, ranges.Length >= 6 ? 1 : 0, Math.Max(0, ranges.Length - 6));
    }

    // Only move a placed lesson inside its week; teacher, room and participants remain
    // unchanged. The same occupancy and unavailability rules as the first pass apply.
    internal static (CalculatedLesson[] Lessons, ScheduleQualityReport Report) Improve(
        PreparedCalculation input, CalculatedLesson[] seed, TimeSpan budget, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var lessons = seed.ToArray();
        var workloads = input.Workloads.ToDictionary(x => x.Id, x => x.Input);
        var slots = input.Slots.OrderBy(s => s.Date).ThenBy(s => s.Start).ToLookup(s => WorkloadCalculation.WeekStart(s.Date));
        var blocks = input.Blocks.ToLookup(x => (x.Input.Kind, x.Input.ResourceId));
        var fixedOccupancy = new OccupancyIndex(input.Occupied);
        var active = seed.SelectMany(x => x.Participants).Select(x => x.GroupId).ToHashSet();
        var known = active.ToDictionary(g => g, _ => new HashSet<int>());
        foreach (var p in seed.SelectMany(x => x.Participants).Where(p => p.Subgroup > 0)) known[p.GroupId].Add(p.Subgroup);
        var existing = new List<(DateOnly Date, Interval Interval, (int Group, int Subgroup)[] People)>();
        foreach (var x in input.Occupied)
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(x.Date, "yyyy-MM-dd", out var date) ||
                !TimeOnly.TryParseExact(x.StartsAt, "HH:mm", out var start) ||
                !TimeOnly.TryParseExact(x.EndsAt, "HH:mm", out var end)) continue;
            var people = x.Groups.SelectMany(p => p.Keys.Where(k => k.StartsWith("groups:id:", StringComparison.Ordinal))
                .Select(k => (Group: int.TryParse(k.AsSpan(10), out var id) ? id : 0, p.Subgroup)))
                .Where(p => active.Contains(p.Group)).Distinct().ToArray();
            foreach (var p in people.Where(p => p.Subgroup > 0)) known[p.Group].Add(p.Subgroup);
            if (people.Length != 0) existing.Add((date, new(start, end, -1), people));
        }
        (int Group, int Subgroup)[] Expand(IEnumerable<(int Group, int Subgroup)> persons) =>
            persons.SelectMany(p => p.Subgroup != 0 || known[p.Group].Count == 0
                ? new[] { p } : known[p.Group].Select(s => (p.Group, s))).Distinct().ToArray();
        var peopleByLesson = lessons.Select(l => Expand(l.Participants.Select(p => (p.GroupId, p.Subgroup)))).ToArray();
        var days = new Dictionary<(int Group, int Subgroup, DateOnly Day), List<Interval>>();
        List<Interval> GetDay((int Group, int Subgroup, DateOnly Day) key)
        {
            if (!days.TryGetValue(key, out var day)) days[key] = day = [];
            return day;
        }
        var dynamicOccupancy = new Dictionary<DateOnly, HashSet<int>>();
        HashSet<int> GetDate(DateOnly date)
        {
            if (!dynamicOccupancy.TryGetValue(date, out var day)) dynamicOccupancy[date] = day = [];
            return day;
        }
        foreach (var e in existing)
            foreach (var p in Expand(e.People)) GetDay((p.Group, p.Subgroup, e.Date)).Add(e.Interval);
        var occupancies = new OccupiedLesson[seed.Length];
        for (var i = 0; i < lessons.Length; i++)
        {
            var l = lessons[i];
            GetDate(l.Date).Add(i);
            occupancies[i] = WorkloadCalculation.ToOccupancy("улучшение расчёта", i + 1, l);
            foreach (var p in peopleByLesson[i]) GetDay((p.Group, p.Subgroup, l.Date)).Add(new(l.StartsAt, l.EndsAt, i));
        }
        QualityScore Snapshot()
        {
            var values = days.Select(p => Score(p.Key.Day, p.Value)).ToArray();
            return new(values.Sum(s => s.Penalty), values.Sum(s => s.Late), values.Sum(s => s.Saturdays),
                values.Sum(s => s.Windows), values.Sum(s => s.Sixth), values.Sum(s => s.BeyondSixth),
                values.Length == 0 ? 0 : values.Max(s => s.Penalty));
        }
        var before = Snapshot();
        var moves = 0;
        var checks = 0;
        var pairedMoves = 0;
        var limited = false;
        int WelfareDelta(int i, CalculatedLesson from, CalculatedLesson to)
        {
            var delta = 0;
            foreach (var p in peopleByLesson[i])
            {
                var oldDay = GetDay((p.Group, p.Subgroup, from.Date));
                var target = from.Date == to.Date ? oldDay : GetDay((p.Group, p.Subgroup, to.Date));
                var prior = Score(from.Date, oldDay).Penalty;
                var incoming = new Interval(to.StartsAt, to.EndsAt, i);
                if (from.Date == to.Date)
                {
                    var next = Score(from.Date, oldDay.Where(x => x.Index != i).Append(incoming)).Penalty;
                    if (next > prior) return 0;
                    delta += next - prior;
                    continue;
                }
                var priorTarget = Score(to.Date, target).Penalty;
                var afterSource = Score(from.Date, oldDay.Where(x => x.Index != i)).Penalty;
                var afterTarget = Score(to.Date, target.Append(incoming)).Penalty;
                if (Math.Max(afterSource, afterTarget) > Math.Max(prior, priorTarget)) return 0;
                delta += afterSource + afterTarget - prior - priorTarget;
            }
            return delta;
        }

        IEnumerable<UnavailabilityItem> Relevant(CalculatedLesson l) => blocks[("teachers", l.TeacherId)].Concat(blocks[("rooms", l.RoomId)])
            .Concat(l.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)]));
        bool Fits(CalculatedLesson l, WorkloadInput w, CalculationSlot slot) => slot.Date >= w.From && slot.Date <= w.To &&
            CalendarStore.AllowsWeek(input.Calendar.Input, w, slot.Date) && (slot.End - slot.Start).TotalMinutes >= (l.EndsAt - l.StartsAt).TotalMinutes;
        CalculatedLesson At(CalculatedLesson l, WorkloadInput w, CalculationSlot slot) => l with { Date = slot.Date, StartsAt = slot.Start,
            EndsAt = slot.Start.AddMinutes(w.DurationMinutes), WeekLabel = CalendarStore.WeekLabel(input.Calendar.Input, slot.Date) };
        bool CanPlace(CalculatedLesson candidate, OccupiedLesson occ, IEnumerable<UnavailabilityItem> relevant, int i, int skip)
        {
            var check = new LessonInput(candidate.Participants[0].GroupId, candidate.TeacherId, candidate.SubjectId, candidate.RoomId,
                candidate.Date, candidate.StartsAt, candidate.EndsAt, candidate.EquipmentIds);
            if (UnavailabilityStore.Conflict(check, relevant, candidate.Participants) is not null) return false;
            var staticCheck = ScheduleOccupancy.Validate(occ, null, fixedOccupancy.Neighbours(occ));
            if (staticCheck.Error is not null || staticCheck.Warnings.Length != 0) return false;
            var neighbours = GetDate(candidate.Date).Where(j => j != i && j != skip && candidate.StartsAt < lessons[j].EndsAt &&
                lessons[j].StartsAt < candidate.EndsAt).Select(j => occupancies[j]);
            return ScheduleOccupancy.Validate(occ, null, neighbours).Error is null;
        }
        void Place(int i, CalculatedLesson candidate, OccupiedLesson occ)
        {
            var previous = lessons[i];
            GetDate(previous.Date).Remove(i); GetDate(candidate.Date).Add(i);
            foreach (var p in peopleByLesson[i])
            {
                GetDay((p.Group, p.Subgroup, previous.Date)).RemoveAll(x => x.Index == i);
                GetDay((p.Group, p.Subgroup, candidate.Date)).Add(new(candidate.StartsAt, candidate.EndsAt, i));
            }
            lessons[i] = candidate;
            occupancies[i] = occ;
            moves++;
        }

        var singlesBudget = TimeSpan.FromTicks(budget.Ticks * 4 / 5);
        var singlesLimited = false;
        for (var pass = 0; pass < 3; pass++)
        {
            var previousMoves = moves;
            foreach (var i in Enumerable.Range(0, lessons.Length)
                .OrderByDescending(i => lessons[i].StartsAt >= LateStart)
                .ThenByDescending(i => peopleByLesson[i].Select(p => GetDay((p.Group, p.Subgroup, lessons[i].Date)).Count).DefaultIfEmpty().Max())
                .ThenByDescending(i => lessons[i].StartsAt))
            {
                ct.ThrowIfCancellationRequested();
                var current = lessons[i];
                var w = workloads[current.WorkloadId];
                var relevantBlocks = Relevant(current).ToArray();
                var bestDelta = 0;
                CalculatedLesson? best = null;
                OccupiedLesson? bestOccupancy = null;
                foreach (var slot in slots[WorkloadCalculation.WeekStart(current.Date)])
                {
                    if (checks >= 160000 || watch.Elapsed >= singlesBudget) { singlesLimited = true; break; }
                    if ((++checks & 127) == 0) ct.ThrowIfCancellationRequested();
                    if ((slot.Date == current.Date && slot.Start == current.StartsAt) || !Fits(current, w, slot)) continue;
                    var candidate = At(current, w, slot);
                    var delta = WelfareDelta(i, current, candidate);
                    if (delta >= bestDelta) continue;
                    var occ = WorkloadCalculation.ToOccupancy("улучшение расчёта", i + 1, candidate);
                    if (!CanPlace(candidate, occ, relevantBlocks, i, -1)) continue;
                    best = candidate; bestDelta = delta; bestOccupancy = occ;
                }
                if (best is not null) Place(i, best, bestOccupancy!);
                if (singlesLimited) break;
            }
            if (singlesLimited || previousMoves == moves) break;
        }
        ct.ThrowIfCancellationRequested();
        // A trip to Saturday may cost more than moving either late lesson alone,
        // but less than leaving both late. Try the two as one atomic candidate.
        if (watch.Elapsed < budget)
        {
            var bySource = Enumerable.Range(0, lessons.Length).Where(i => lessons[i].StartsAt >= LateStart && lessons[i].Date.DayOfWeek != DayOfWeek.Saturday)
                .GroupBy(i => (lessons[i].Date, string.Join(";", peopleByLesson[i].Order().Select(p => $"{p.Group}/{p.Subgroup}")))).ToArray();
            foreach (var batch in bySource)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var (i, j) in batch.SelectMany((i, n) => batch.Skip(n + 1).Select(j => (i, j))))
                {
                    if (watch.Elapsed >= budget || checks >= 180000) { limited = true; break; }
                    var first = lessons[i]; var second = lessons[j];
                    if (first.Date != batch.Key.Date || second.Date != batch.Key.Date) continue;
                    var firstWork = workloads[first.WorkloadId]; var secondWork = workloads[second.WorkloadId];
                    var firstBlocks = Relevant(first).ToArray(); var secondBlocks = Relevant(second).ToArray();
                    var saturday = slots[WorkloadCalculation.WeekStart(first.Date)].Where(s =>
                        s.Date.DayOfWeek == DayOfWeek.Saturday && s.Start < LateStart).ToArray();
                    foreach (var a in saturday.Where(a => Fits(first, firstWork, a)))
                    {
                        if (++checks > 180000 || watch.Elapsed >= budget) { limited = true; break; }
                        var nextA = At(first, firstWork, a);
                        var occA = WorkloadCalculation.ToOccupancy("парный перенос", i + 1, nextA);
                        if (!CanPlace(nextA, occA, firstBlocks, i, j)) continue;
                        foreach (var b in saturday.Where(b => b.Date == a.Date && Fits(second, secondWork, b)))
                        {
                            if (++checks > 180000 || watch.Elapsed >= budget) { limited = true; break; }
                            var nextB = At(second, secondWork, b);
                            if (nextA.StartsAt < nextB.EndsAt && nextB.StartsAt < nextA.EndsAt) continue;
                            var delta = 0;
                            foreach (var p in peopleByLesson[i])
                            {
                                var src = GetDay((p.Group, p.Subgroup, first.Date));
                                var dst = GetDay((p.Group, p.Subgroup, a.Date));
                                var prevA = Score(first.Date, src).Penalty;
                                var prevB = Score(a.Date, dst).Penalty;
                                var afterA = Score(first.Date, src.Where(l => l.Index != i && l.Index != j)).Penalty;
                                var afterB = Score(a.Date, dst.Append(new(nextA.StartsAt, nextA.EndsAt, i)).Append(new(nextB.StartsAt, nextB.EndsAt, j))).Penalty;
                                if (Math.Max(afterA, afterB) > Math.Max(prevA, prevB)) { delta = 0; break; }
                                delta += afterA + afterB - prevA - prevB;
                            }
                            if (delta >= 0) continue;
                            var occB = WorkloadCalculation.ToOccupancy("парный перенос", j + 1, nextB);
                            if (!CanPlace(nextB, occB, secondBlocks, i, j)) continue;
                            Place(i, nextA, occA);
                            Place(j, nextB, occB);
                            pairedMoves++;
                            break;
                        }
                        if (lessons[i].Date != first.Date || limited) break;
                    }
                    if (limited) break;
                }
                if (limited) break;
            }
        }
        ct.ThrowIfCancellationRequested();
        return (lessons, new(before, Snapshot(), moves, pairedMoves, Math.Min(checks, 180000), watch.ElapsedMilliseconds, limited || singlesLimited));
    }
}
