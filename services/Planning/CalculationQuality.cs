record CalculationQuality(int GroupWindows, int SinglePairGroupDays)
{
    internal static CalculationQuality Measure(PreparedCalculation input, IReadOnlyCollection<CalculatedLesson> placed,
        CancellationToken ct, GroupGapContext? context = null)
    {
        var slots = input.Slots.Select(s => (s.Date, s.Start, s.End)).ToArray();
        context ??= GroupGapEvaluation.Prepare(slots, input.Occupied, input.Workloads.SelectMany(w => w.Input.Participants), ct);
        var groupDays = new Dictionary<(int GroupId, DateOnly Date), int>();
        foreach (var lesson in placed)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var groupId in lesson.Participants.Select(p => p.GroupId).Distinct())
            {
                var key = (groupId, lesson.Date);
                groupDays[key] = groupDays.GetValueOrDefault(key) + 1;
            }
        }
        return new(GroupGapEvaluation.Count(slots, context, placed, ct), groupDays.Values.Count(count => count == 1));
    }
}
