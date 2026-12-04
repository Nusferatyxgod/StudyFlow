using System.Globalization;

sealed class WorkloadEvidence
{
    private (int Count, string? Example) weekly, unavailable, occupied;
    internal void Weekly(DateOnly date, TimeOnly time) => Note(ref weekly, date, time, "достигнут недельный объём");
    internal void Unavailable(DateOnly date, TimeOnly time, string detail) => Note(ref unavailable, date, time, detail);
    internal void Occupied(DateOnly date, TimeOnly time, string detail) => Note(ref occupied, date, time, detail);
    internal bool HadOccupancy => occupied.Count > 0;
    private static void Note(ref (int Count, string? Example) entry, DateOnly date, TimeOnly time, string detail)
    {
        entry.Count++;
        entry.Example ??= $"{date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)} в {time.ToString("HH:mm", CultureInfo.InvariantCulture)}: {detail}";
    }

    internal static string NoSlot(WorkloadInput input, CalendarInput calendar,
        IEnumerable<(DateOnly Date, TimeOnly Start, TimeOnly End)> slots)
    {
        var dates = $"{input.From:dd.MM.yyyy}–{input.To:dd.MM.yyyy}";
        var inRange = slots.Where(s => s.Date >= input.From && s.Date <= input.To).ToArray();
        if (inRange.Length == 0) return $"В календаре нет интервалов на даты {dates} (с учётом исключённых дней).";
        var allowed = inRange.Where(s => CalendarStore.AllowsWeek(calendar, input, s.Date)).ToArray();
        if (allowed.Length == 0) return $"На даты {dates} есть интервалы, но ни один не на разрешённой неделе.";
        var longest = (int)allowed.Max(s => (s.End - s.Start).TotalMinutes);
        return $"С {dates} на разрешённых неделях нужен интервал от {input.DurationMinutes} мин. Самый длинный доступный интервал: {longest} мин.";
    }

    internal string Describe(int slots) {
        var reasons = new[] { (Label: "недельный предел", Entry: weekly), (Label: "недоступность", Entry: unavailable),
            (Label: "занятость", Entry: occupied) }.Where(x => x.Entry.Count > 0).ToArray();
        if (reasons.Length == 0) return $"На {slots} подходящих интервалах не найден свободный вариант.";
        return $"Подходящих интервалов: {slots}. При проверке встречались причины: " +
            string.Join("; ", reasons.Select(x => $"{x.Label} (например, {x.Entry.Example!.TrimEnd('.')})")) + ".";
    }

    internal static string NoRoom(WorkloadInput input, CatalogItem?[] groups, Dictionary<string, CatalogItem[]> data, bool allowUnchecked)
    {
        var rooms = data["rooms"];
        if (rooms.Length == 0) return "В справочнике нет аудиторий.";
        var students = groups.DistinctBy(x => x!.Id).Sum(x => (long)(x!.StudentCount ?? 0));
        var fullSizeKnown = groups.All(x => x!.StudentCount.HasValue);
        var capacity = rooms.Where(r => CapacityPolicy.Allows(groups,r,allowUnchecked,out _)).ToArray();
        var equipment = rooms.Where(r => input.EquipmentIds.Length == 0 ||
            r.EquipmentKnown && input.EquipmentIds.All(r.EquipmentIds.Contains)).ToArray();
        var demand = fullSizeKnown ? $"{students} мест" : $"не менее {students} мест (часть численности не указана)";
        var largest = rooms.Where(r => r.Capacity.HasValue).Select(r => r.Capacity!.Value).DefaultIfEmpty().Max();
        var names = string.Join(", ", data["equipment"].Where(e => input.EquipmentIds.Contains(e.Id)).Select(e => e.Name));
        var sizeText = $"Требуется {demand}. " +
            (largest > 0 ? $"Максимальная указанная вместимость: {largest}. " : "Подтверждённых значений вместимости нет. ");
        if (input.EquipmentIds.Length == 0)
            return "Нет подходящей аудитории по вместимости. " + sizeText;
        var equipmentText = $"Оснащение: {names}. Аудиторий с подтверждённым комплектом: {equipment.Length}.";
        if (capacity.Length > 0 && equipment.Length > 0)
            return $"Требования к вместимости и оснащению по отдельности выполняются, но ни одна аудитория не проходит обе проверки. {sizeText}{equipmentText}";
        return $"Подходящих аудиторий по вместимости: {capacity.Length}. {sizeText}{equipmentText}";
    }
}
