// Окном считается целый интервал календаря между занятыми интервалами группы.
static class GroupGapEvaluation
{
    internal static HashSet<(int GroupId, DateOnly Date, TimeOnly Start)> Existing(
        (DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, IEnumerable<OccupiedLesson> occupied, HashSet<int> relevantGroups, CancellationToken ct)
    {
        var byDate = slots.ToLookup(s => s.Date);
        var result = new HashSet<(int, DateOnly, TimeOnly)>();
        foreach (var lesson in occupied)
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(lesson.Date, "yyyy-MM-dd", out var date) ||
                !TimeOnly.TryParseExact(lesson.StartsAt, "HH:mm", out var start) || !TimeOnly.TryParseExact(lesson.EndsAt, "HH:mm", out var end)) continue;
            var groups = lesson.Groups.SelectMany(g => g.Keys).Where(k => k.StartsWith("groups:id:", StringComparison.Ordinal))
                .Select(k => int.TryParse(k.AsSpan("groups:id:".Length), out var id) ? id : 0).Where(relevantGroups.Contains).Distinct().ToArray();
            foreach (var slot in byDate[date].Where(s => s.Start < end && start < s.End))
                foreach (var group in groups) result.Add((group, date, slot.Start));
        }
        return result;
    }
    internal static int Count((DateOnly Date, TimeOnly Start, TimeOnly End)[] slots,
        HashSet<(int GroupId, DateOnly Date, TimeOnly Start)> existing, IEnumerable<CalculatedLesson> lessons)
    {
        var busy = new HashSet<(int GroupId, DateOnly Date, TimeOnly Start)>(existing);
        foreach (var lesson in lessons)
            foreach (var group in lesson.Participants.Select(p => p.GroupId).Distinct())
                foreach (var slot in slots.Where(s => s.Date == lesson.Date && s.Start < lesson.EndsAt && lesson.StartsAt < s.End))
                    busy.Add((group, slot.Date, slot.Start));
        var days = busy.Select(x => (x.GroupId, x.Date)).Distinct();
        var byDate = slots.ToLookup(s => s.Date);
        var total = 0;
        foreach (var (group, date) in days)
        {
            var order = byDate[date].OrderBy(s => s.Start).ToArray();
            var indices = Enumerable.Range(0, order.Length).Where(i => busy.Contains((group, date, order[i].Start))).ToArray();
            if (indices.Length > 1) total += indices[^1] - indices[0] + 1 - indices.Length;
        }
        return total;
    }
}
