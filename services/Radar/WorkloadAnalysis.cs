public record WorkloadDayInput(DateOnly Date, int Count, long Minutes);

public record WorkloadPreview(
    DateOnly Date,
    int ExistingCount,
    long ExistingMinutes,
    long ProjectedMinutes,
    bool Overloaded,
    IReadOnlyList<WorkloadDayInput> Alternatives);

public static class WorkloadAnalysis
{
    public const int AdvisoryMinutes = 180;
    private const int NearbyDays = 3;

    // 'Minutes' describes the existing group-wide deadlines. The proposed
    // work has the same estimated duration on every candidate date.
    public static WorkloadPreview Analyze(
        IReadOnlyList<WorkloadDayInput> existing, DateOnly today, DateOnly target, int newMinutes)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentOutOfRangeException.ThrowIfNegative(newMinutes);

        var start = Math.Max(today.DayNumber, target.DayNumber - NearbyDays);
        var end = Math.Min(DateOnly.MaxValue.DayNumber, target.DayNumber + NearbyDays);
        var totals = new Dictionary<DateOnly, WorkloadDayInput>(NearbyDays * 2 + 1);
        foreach (var row in existing)
        {
            if (row.Date != target && (row.Date.DayNumber < start || row.Date.DayNumber > end))
                continue;
            var previous = totals.GetValueOrDefault(row.Date);
            totals[row.Date] = previous is null ? row : new(row.Date,
                checked(previous.Count + row.Count), checked(previous.Minutes + row.Minutes));
        }

        WorkloadDayInput On(DateOnly date) => totals.GetValueOrDefault(date) ?? new(date, 0, 0);
        var selected = On(target);
        var projected = checked(selected.Minutes + newMinutes);
        var alternatives = new List<WorkloadDayInput>(NearbyDays * 2);
        for (var day = start; day <= end; day++)
        {
            if (day == target.DayNumber)
                continue;
            var option = On(DateOnly.FromDayNumber(day));
            if (option.Minutes < selected.Minutes)
                alternatives.Add(option);
        }

        // Prefer lower existing load first; ties go to the closer date,
        // then to the earlier calendar date. Empty dates count as zero.
        return new(target, selected.Count, selected.Minutes, projected, projected > AdvisoryMinutes,
            alternatives.OrderBy(day => day.Minutes)
                .ThenBy(day => Math.Abs(day.Date.DayNumber - target.DayNumber))
                .ThenBy(day => day.Date)
                .Take(3)
                .ToArray());
    }
}
