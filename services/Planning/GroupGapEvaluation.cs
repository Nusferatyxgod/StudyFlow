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

    internal static int Count((DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, GroupGapContext context, IEnumerable<CalculatedLesson> lessons)
    {
        var busy = new HashSet<(int GroupId, int Subgroup, DateOnly Date, TimeOnly Start)>(context.Existing);
        foreach (var lesson in lessons)
        foreach (var (group, subgroup) in Expand(context, lesson.Participants.Select(p => (p.GroupId, p.Subgroup))))
        foreach (var slot in slots.Where(s => s.Date == lesson.Date && s.Start < lesson.EndsAt && lesson.StartsAt < s.End))
            busy.Add((group, subgroup, slot.Date, slot.Start));
        var days = busy.Select(x => (x.GroupId, x.Subgroup, x.Date)).Distinct();
        var byDate = slots.ToLookup(s => s.Date);
        var total = 0;
        foreach (var (group, subgroup, date) in days)
        {
            var order = byDate[date].OrderBy(s => s.Start).ToArray();
            var indices = Enumerable.Range(0, order.Length).Where(i => busy.Contains((group, subgroup, date, order[i].Start))).ToArray();
            if (indices.Length > 1) total += indices[^1] - indices[0] + 1 - indices.Length;
        }
        return total;
    }
}
