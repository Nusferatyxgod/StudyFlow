record ResourceUnavailability(string Kind, int ResourceId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, string Reason, DateOnly? Until = null, int[]? Weekdays = null, DateOnly[]? ExcludedDates = null, int Subgroup = 0)
{
    internal bool AppliesAt(DateOnly date, TimeOnly start, TimeOnly end)
    {
        var weekday = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
        return Date <= date && (Until ?? Date) >= date &&
            (Until is null || (Weekdays ?? []).Contains(weekday)) &&
            !(ExcludedDates ?? []).Contains(date) && StartsAt < end && EndsAt > start;
    }
}

record UnavailabilityItem(int Id, int Version, ResourceUnavailability Input);
