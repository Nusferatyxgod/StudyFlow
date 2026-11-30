using System.Numerics;

// Оценка по всем известным подгруппам; 0 означает всю группу.
record GroupGapContext(Dictionary<int, int[]> Subgroups, HashSet<(int GroupId, int Subgroup, DateOnly Date, TimeOnly Start)> Existing);
static class GroupGapEvaluation
{
    internal static GroupGapContext Prepare((DateOnly Date, TimeOnly Start, TimeOnly End)[] slots,
        IEnumerable<OccupiedLesson> occupied, IEnumerable<WorkloadParticipant> participants, CancellationToken ct)
    {
        var selected = participants.ToArray();
        var relevant = selected.Select(p => p.GroupId).ToHashSet();
        var known = relevant.ToDictionary(g => g, _ => new HashSet<int>());
        foreach (var participant in selected.Where(p => p.Subgroup > 0)) known[participant.GroupId].Add(participant.Subgroup);
        var existingLessons = new List<(DateOnly Date, TimeOnly Start, TimeOnly End, (int Group, int Subgroup)[] Groups)>();
        foreach (var lesson in occupied)
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(lesson.Date, "yyyy-MM-dd", out var date) ||
                !TimeOnly.TryParseExact(lesson.StartsAt, "HH:mm", out var start) || !TimeOnly.TryParseExact(lesson.EndsAt, "HH:mm", out var end)) continue;
            var groups = lesson.Groups.SelectMany(g => g.Keys.Where(k => k.StartsWith("groups:id:", StringComparison.Ordinal))
                .Select(k => (Group: int.TryParse(k.AsSpan("groups:id:".Length), out var id) ? id : 0, g.Subgroup)))
                .Where(g => relevant.Contains(g.Group)).Distinct().ToArray();
            foreach (var (group, subgroup) in groups.Where(g => g.Subgroup > 0)) known[group].Add(subgroup);
            if (groups.Length > 0) existingLessons.Add((date, start, end, groups));
        }
        var context = new GroupGapContext(known.ToDictionary(x => x.Key, x => x.Value.Count == 0 ? new[] { 0 } : x.Value.Order().ToArray()), []);
        var byDate = slots.ToLookup(s => s.Date);
        foreach (var lesson in existingLessons)
        foreach (var slot in byDate[lesson.Date].Where(s => s.Start < lesson.End && lesson.Start < s.End))
        foreach (var (group, subgroup) in Expand(context, lesson.Groups)) context.Existing.Add((group, subgroup, lesson.Date, slot.Start));
        return context;
    }
    internal static IEnumerable<(int Group, int Subgroup)> Expand(GroupGapContext context, IEnumerable<(int Group, int Subgroup)> participants) =>
        participants.SelectMany(p => p.Subgroup == 0 ? context.Subgroups[p.Group].Select(subgroup => (p.Group, subgroup)) : [(p.Group, p.Subgroup)]).Distinct();

    internal static int Count((DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, GroupGapContext context,
        IEnumerable<CalculatedLesson> lessons, CancellationToken ct = default)
    {
        var busy = new HashSet<(int GroupId, int Subgroup, DateOnly Date, TimeOnly Start)>(context.Existing);
        var byDate = slots.ToLookup(s => s.Date);
        foreach (var lesson in lessons)
        {
            ct.ThrowIfCancellationRequested();
            var participants = Expand(context, lesson.Participants.Select(p => (p.GroupId, p.Subgroup))).ToArray();
            foreach (var slot in byDate[lesson.Date].Where(s => s.Start < lesson.EndsAt && lesson.StartsAt < s.End))
            foreach (var (group, subgroup) in participants)
                busy.Add((group, subgroup, slot.Date, slot.Start));
        }
        var days = busy.Select(x => (x.GroupId, x.Subgroup, x.Date)).Distinct();
        var total = 0;
        foreach (var (group, subgroup, date) in days)
        {
            ct.ThrowIfCancellationRequested();
            var order = byDate[date].OrderBy(s => s.Start).ToArray();
            var indices = Enumerable.Range(0, order.Length).Where(i => busy.Contains((group, subgroup, date, order[i].Start))).ToArray();
            if (indices.Length > 1) total += indices[^1] - indices[0] + 1 - indices.Length;
        }
        return total;
    }
}

// Индекс занятых интервалов по группе, подгруппе и дате.
sealed class GroupGapIndex
{
    private readonly Dictionary<DateOnly, (TimeOnly Start, TimeOnly End)[]> slotsByDate;
    private readonly Dictionary<(int Group, int Subgroup, DateOnly Date), BigInteger> occupied = [];

    internal GroupGapIndex(IEnumerable<(DateOnly Date, TimeOnly Start, TimeOnly End)> slots, GroupGapContext context)
    {
        slotsByDate = slots.GroupBy(s => s.Date).ToDictionary(day => day.Key,
            day => day.OrderBy(s => s.Start).Select(s => (s.Start, s.End)).ToArray());
        foreach (var day in context.Existing.GroupBy(s => (s.GroupId, s.Subgroup, s.Date)))
        {
            var starts = day.Select(s => s.Start).ToHashSet();
            var slotsOfDay = slotsByDate[day.Key.Date];
            BigInteger mask = 0;
            for (var i = 0; i < slotsOfDay.Length; i++)
                if (starts.Contains(slotsOfDay[i].Start)) mask |= BigInteger.One << i;
            occupied[day.Key] = mask;
        }
    }

    internal BigInteger Cover(DateOnly date, TimeOnly start, TimeOnly end)
    {
        BigInteger mask = 0;
        var slots = slotsByDate[date];
        for (var i = 0; i < slots.Length; i++)
            if (start < slots[i].End && slots[i].Start < end) mask |= BigInteger.One << i;
        return mask;
    }

    internal (int WindowDelta, int ActiveTracks) Score((int Group, int Subgroup)[] participants, DateOnly date, BigInteger added)
    {
        var delta = 0;
        var activeTracks = 0;
        foreach (var participant in participants)
        {
            var before = occupied.GetValueOrDefault((participant.Group, participant.Subgroup, date));
            delta += Count(before | added) - Count(before);
            if (!before.IsZero) activeTracks++;
        }
        return (delta, activeTracks);
    }

    internal void Add((int Group, int Subgroup)[] participants, DateOnly date, BigInteger added)
    {
        foreach (var participant in participants)
        {
            var key = (participant.Group, participant.Subgroup, date);
            occupied[key] = occupied.GetValueOrDefault(key) | added;
        }
    }

    private static int Count(BigInteger mask) => mask.IsZero ? 0 :
        (int)mask.GetBitLength() - (int)BigInteger.TrailingZeroCount(mask) - (int)BigInteger.PopCount(mask);
}
