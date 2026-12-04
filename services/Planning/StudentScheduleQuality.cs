using System.Diagnostics;
using StudyFlow.Shared;

record QualityScore(int Penalty, int Late, int Saturdays, int Windows, int Sixth, int BeyondSixth, int WorstDay);
record ScheduleQualityReport(QualityScore Before, QualityScore After, int Moves, int CandidatesChecked, long ElapsedMs, bool LimitReached);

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
                var relevantBlocks = blocks[("teachers", current.TeacherId)].Concat(blocks[("rooms", current.RoomId)])
                    .Concat(current.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)])).ToArray();
                var bestDelta = 0;
                CalculatedLesson? best = null;
                OccupiedLesson? bestOccupancy = null;
                foreach (var slot in slots[WorkloadCalculation.WeekStart(current.Date)])
                {
                    if (checks >= 180000 || watch.Elapsed >= budget) { limited = true; break; }
                    if ((++checks & 127) == 0) ct.ThrowIfCancellationRequested();
                    if ((slot.Date == current.Date && slot.Start == current.StartsAt) ||
                        slot.Date < w.From || slot.Date > w.To || !CalendarStore.AllowsWeek(input.Calendar.Input, w, slot.Date) ||
                        (slot.End - slot.Start).TotalMinutes < w.DurationMinutes) continue;
                    var candidate = current with { Date = slot.Date, StartsAt = slot.Start, EndsAt = slot.Start.AddMinutes(w.DurationMinutes),
                        WeekLabel = CalendarStore.WeekLabel(input.Calendar.Input, slot.Date) };
                    var delta = WelfareDelta(i, current, candidate);
                    if (delta >= bestDelta) continue;
                    var check = new LessonInput(current.Participants[0].GroupId, current.TeacherId, current.SubjectId, current.RoomId,
                        candidate.Date, candidate.StartsAt, candidate.EndsAt, current.EquipmentIds);
                    if (UnavailabilityStore.Conflict(check, relevantBlocks, current.Participants) is not null) continue;
                    var occ = WorkloadCalculation.ToOccupancy("улучшение расчёта", i + 1, candidate);
                    var staticCheck = ScheduleOccupancy.Validate(occ, null, fixedOccupancy.Neighbours(occ));
                    if (staticCheck.Error is not null || staticCheck.Warnings.Length != 0) continue;
                    var neighbours = GetDate(candidate.Date).Where(j => j != i && candidate.StartsAt < lessons[j].EndsAt &&
                        lessons[j].StartsAt < candidate.EndsAt).Select(j => occupancies[j]);
                    if (ScheduleOccupancy.Validate(occ, null, neighbours).Error is not null) continue;
                    best = candidate; bestDelta = delta; bestOccupancy = occ;
                }
                if (best is not null)
                {
                    GetDate(current.Date).Remove(i); GetDate(best.Date).Add(i);
                    foreach (var p in peopleByLesson[i])
                    {
                        GetDay((p.Group, p.Subgroup, current.Date)).RemoveAll(x => x.Index == i);
                        GetDay((p.Group, p.Subgroup, best.Date)).Add(new(best.StartsAt, best.EndsAt, i));
                    }
                    lessons[i] = best;
                    occupancies[i] = bestOccupancy!;
                    moves++;
                }
                if (limited) break;
            }
            if (limited || previousMoves == moves) break;
        }
        ct.ThrowIfCancellationRequested();
        return (lessons, new(before, Snapshot(), moves, checks, watch.ElapsedMilliseconds, limited));
    }
}
