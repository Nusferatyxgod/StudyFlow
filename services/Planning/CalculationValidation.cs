using StudyFlow.Shared;

// Проверяет объединённый результат независимо от разбиения и локального решателя.
// Неполный, но допустимый результат является корректной контрольной точкой.
static class CalculationValidation
{
    public static string? Validate(PreparedCalculation input, IReadOnlyList<CalculatedLesson> lessons, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (input is null || lessons is null) return "Отсутствует снимок расчёта или набор занятий.";
        var catalog = new Dictionary<string, Dictionary<int, CatalogItem>>();
        foreach (var kind in new[] { "subjects", "groups", "teachers", "rooms", "equipment" })
        {
            if (!input.Data.TryGetValue(kind, out var entries)) return "Снимок справочников неполон.";
            var byId = new Dictionary<int, CatalogItem>();
            foreach (var entry in entries)
                if (entry is null || !byId.TryAdd(entry.Id, entry)) return "В снимке справочников повторяются идентификаторы.";
            catalog.Add(kind, byId);
        }
        var workloads = new Dictionary<int, WorkloadRules>();
        foreach (var workload in input.Workloads)
        {
            var source = workload.Input;
            var assigned = input.Assigned.GetValueOrDefault(workload.Id);
            if (assigned < 0 || assigned > source.LessonCount) return $"Некорректный остаток нагрузки №{workload.Id}.";
            var rules = new WorkloadRules(workload,
                source.Participants.Select(p => (p.GroupId, p.Subgroup)).ToHashSet(),
                source.TeacherIds.ToHashSet(), source.EquipmentIds.ToHashSet(),
                source.Participants.Select(p => catalog["groups"].GetValueOrDefault(p.GroupId)).ToArray());
            if (!workloads.TryAdd(workload.Id, rules)) return "В снимке повторяются записи нагрузки.";
        }
        var slots = input.Slots.ToLookup(slot => (slot.Date, slot.Start));
        var excluded = input.Calendar.Input.ExcludedDates.ToHashSet();
        var weeks = new Dictionary<(int Workload, DateOnly Week), int>();
        foreach (var assigned in input.Weeks)
        {
            if (assigned.Count < 0 || !weeks.TryAdd((assigned.WorkloadId, assigned.Week), assigned.Count))
                return "Некорректный снимок ранее назначенных занятий по неделям.";
        }
        var blocks = input.Blocks.ToLookup(block => (block.Input.Kind, block.Input.ResourceId));
        var occupancy = new OccupancyIndex(input.Occupied);
        var identities = new HashSet<(int Workload, int Number)>();
        var counts = new Dictionary<int, int>();
        foreach (var lesson in lessons)
        {
            ct.ThrowIfCancellationRequested();
            if (lesson is null) return "В результате присутствует пустое занятие.";
            if (!workloads.TryGetValue(lesson.WorkloadId, out var rule)) return $"В результате есть неизвестная нагрузка №{lesson.WorkloadId}.";
            var source = rule.Workload.Input;
            var remaining = source.LessonCount - input.Assigned.GetValueOrDefault(lesson.WorkloadId);
            if (lesson.Number <= 0 || lesson.Number > remaining || !identities.Add((lesson.WorkloadId, lesson.Number)))
                return $"Некорректный или повторный номер занятия нагрузки №{lesson.WorkloadId}.";
            var count = counts.GetValueOrDefault(lesson.WorkloadId) + 1;
            if (count > remaining) return $"Превышен остаток нагрузки №{lesson.WorkloadId}.";
            counts[lesson.WorkloadId] = count;
            if (lesson.SubjectId != source.SubjectId || !string.Equals(lesson.Kind, source.Kind, StringComparison.Ordinal) ||
                lesson.Participants is null || lesson.Participants.Any(p => p is null) ||
                lesson.Participants.Length != rule.Participants.Count || !rule.Participants.SetEquals(lesson.Participants.Select(p => (p.GroupId, p.Subgroup))) ||
                lesson.EquipmentIds is null || lesson.EquipmentIds.Length != rule.Equipment.Count || !rule.Equipment.SetEquals(lesson.EquipmentIds))
                return $"Состав занятия нагрузки №{lesson.WorkloadId} не соответствует исходной нагрузке.";
            if (rule.Participants.Count == 0 || !catalog["subjects"].ContainsKey(lesson.SubjectId) ||
                !rule.Teachers.Contains(lesson.TeacherId) || !catalog["teachers"].TryGetValue(lesson.TeacherId, out var teacher) ||
                !teacher.SubjectIds.Contains(lesson.SubjectId) || !catalog["rooms"].TryGetValue(lesson.RoomId, out var room) ||
                rule.Equipment.Any(id => !catalog["equipment"].ContainsKey(id)) ||
                lesson.ComputerRoomFallback != !ComputerRoomFallback.HasAll(room, lesson.EquipmentIds) ||
                lesson.ComputerRoomFallback && (!input.Request.AllowComputerRoomFallback || lesson.CapacityUnchecked ||
                    !ComputerRoomFallback.Allows(room, lesson.EquipmentIds, catalog["equipment"].Values)))
                return $"Ресурсы занятия нагрузки №{lesson.WorkloadId} не соответствуют справочникам.";
            if (!CapacityPolicy.Allows(rule.Groups, room, input.Request.AllowUnverifiedCapacity, out var uncheckedCapacity) ||
                lesson.CapacityUnchecked != uncheckedCapacity)
                return $"Некорректная проверка вместимости для нагрузки №{lesson.WorkloadId}.";
            var calendar = input.Calendar.Input;
            if (lesson.Date < source.From || lesson.Date > source.To || lesson.Date < calendar.From || lesson.Date > calendar.To ||
                excluded.Contains(lesson.Date) || !CalendarStore.AllowsWeek(calendar, source, lesson.Date) ||
                !string.Equals(lesson.WeekLabel, CalendarStore.WeekLabel(calendar, lesson.Date), StringComparison.Ordinal) ||
                lesson.StartsAt >= lesson.EndsAt || (lesson.EndsAt - lesson.StartsAt).Ticks != source.DurationMinutes * TimeSpan.TicksPerMinute ||
                !slots[(lesson.Date, lesson.StartsAt)].Any(slot => lesson.EndsAt <= slot.End))
                return $"Дата или время занятия нагрузки №{lesson.WorkloadId} не соответствует календарю и нагрузке.";
            var week = (lesson.WorkloadId, WorkloadCalculation.WeekStart(lesson.Date));
            var weekCount = weeks.GetValueOrDefault(week) + 1;
            if (source.WeeklyLimit(week.Item2) is { } maximum && weekCount > maximum)
                return $"Превышен недельный предел нагрузки №{lesson.WorkloadId}.";
            weeks[week] = weekCount;
            var relevantBlocks = blocks[("teachers", lesson.TeacherId)].Concat(blocks[("rooms", lesson.RoomId)])
                .Concat(lesson.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)]));
            var manual = new LessonInput(lesson.Participants[0].GroupId, lesson.TeacherId, lesson.SubjectId, lesson.RoomId,
                lesson.Date, lesson.StartsAt, lesson.EndsAt, lesson.EquipmentIds);
            if (UnavailabilityStore.Conflict(manual, relevantBlocks, lesson.Participants) is { } unavailable)
                return $"Нагрузка №{lesson.WorkloadId}: {unavailable}";
            var candidate = WorkloadCalculation.ToOccupancy("объединённый расчёт", identities.Count, lesson);
            if (ScheduleOccupancy.Validate(candidate, null, occupancy.Neighbours(candidate)).Error is { } conflict)
                return $"Нагрузка №{lesson.WorkloadId}: {conflict}";
            occupancy.Add(candidate);
        }
        return null;
    }

    private sealed record WorkloadRules(WorkloadItem Workload, HashSet<(int GroupId, int Subgroup)> Participants,
        HashSet<int> Teachers, HashSet<int> Equipment, CatalogItem?[] Groups);
}
