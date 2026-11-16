// Неизвестные данные не заменяются вымышленными числами.
static class CapacityPolicy
{
    public static bool Allows(CatalogItem?[] groups, CatalogItem room, bool allowUnchecked, out bool uncheckedCapacity)
    {
        uncheckedCapacity = true;
        if (groups.Any(group => group is null)) return false;
        var unique = groups.DistinctBy(group => group!.Id).ToArray();
        var knownStudents = unique.Sum(group => (long)(group!.StudentCount ?? 0));
        if (room.Capacity is {} capacity && knownStudents > capacity) return false;
        uncheckedCapacity = room.Capacity is null || unique.Any(group => group!.StudentCount is null);
        return allowUnchecked || !uncheckedCapacity;
    }
}
