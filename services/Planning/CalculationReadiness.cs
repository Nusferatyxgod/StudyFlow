record ReadinessIssue(string Code, string Message, bool Blocking, DateOnly? WeekStart = null);
record WorkloadReadiness(int WorkloadId, int SubjectId, int Remaining, ReadinessIssue[] Issues);
record ReadinessReport(int CheckedWorkloads, int PairsToSchedule, int BlockedWorkloads, WorkloadReadiness[] WorkloadsWithIssues);

static class CalculationReadiness
{
    internal static ReadinessReport Check(PreparedCalculation input, CancellationToken ct)
    {
        var problems = new List<WorkloadReadiness>();
        var assignedWeeks = input.Weeks.ToDictionary(week => (week.WorkloadId, week.Week), week => week.Count);
        var calendar = input.Calendar.Input;
        var pairsToSchedule = 0;
        foreach (var item in input.Workloads)
        {
            ct.ThrowIfCancellationRequested();
            var workload = item.Input;
            var remaining = workload.LessonCount - input.Assigned.GetValueOrDefault(item.Id);
            if (remaining == 0) continue;
            pairsToSchedule += remaining;
            var issues = new List<ReadinessIssue>();
            var resources = WorkloadResources.Resolve(workload, input.Data);
            if (resources.MissingSubject)
                issues.Add(new("missing_subject", "Выберите существующую дисциплину в записи нагрузки.", true));
            if (resources.Groups.Any(group => group is null))
                issues.Add(new("missing_group", "Одна из групп удалена. Уточните участников в записи нагрузки.", true));
            if (resources.MissingEquipment)
                issues.Add(new("missing_equipment", "Одна из позиций оборудования удалена. Уточните требования в записи нагрузки.", true));
            if (workload.TeacherIds.Length == 0)
                issues.Add(new("no_teachers", "Добавьте допустимого преподавателя в запись нагрузки.", true));
            else if (resources.Teachers.Length != workload.TeacherIds.Length)
                issues.Add(new("invalid_teachers", "Уточните список преподавателей. Все выбранные преподаватели должны быть закреплены за дисциплиной.", true));

            if (!resources.MissingEquipment && resources.Groups.All(group => group is not null))
            {
                var rooms = input.Data["rooms"];
                var eligible = resources.MatchRooms(workload, rooms, allowUnverified: true);
                if (eligible.Length == 0)
                {
                    if (workload.EquipmentIds.Length > 0 && !rooms.Any(room => WorkloadResources.MeetsEquipment(workload, room)))
                        issues.Add(new("equipment_unavailable", "Уточните оснащение аудиторий или требуемое оборудование. Подходящего подтверждённого оснащения в справочнике нет.", true));
                    else
                        issues.Add(new("no_rooms", "В справочнике нет подходящей аудитории по численности участников и оснащению.", true));
                }
                else if (!eligible.Any(room => CapacityPolicy.Allows(resources.Groups, room, allowUnchecked: false, out _)))
                {
                    var detail = resources.Groups.Any(group => group!.StudentCount is null)
                        ? "Укажите численность выбранных групп в справочнике."
                        : "Укажите вместимость подходящих аудиторий в справочнике.";
                    var unverified = input.Request.AllowUnverifiedCapacity;
                    issues.Add(new("unverified_capacity", detail + (unverified
                        ? " До уточнения возможны только предварительные варианты."
                        : " Для расчёта нужна подтверждённая вместимость."), !unverified));
                }
            }

            var slotsByWeek = input.Slots.Where(slot => CalendarStore.AllowsSlot(calendar, workload, slot.Date, slot.Start, slot.End))
                .GroupBy(slot => WorkloadCalculation.WeekStart(slot.Date)).ToDictionary(week => week.Key, week => week.Count());
            if (workload.WeekTargets is { Length: > 0 } targets)
            {
                foreach (var target in targets.OrderBy(week => week.WeekStart))
                {
                    var needed = target.LessonCount - assignedWeeks.GetValueOrDefault((item.Id, target.WeekStart));
                    var available = slotsByWeek.GetValueOrDefault(target.WeekStart);
                    if (needed > available)
                        issues.Add(new("week_slots", $"В календаре подходящих интервалов — {available}, осталось пар — {needed}. Проверьте интервалы и тип недели.", true, target.WeekStart));
                }
            }
            else
            {
                var available = slotsByWeek.Sum(week => workload.WeeklyLimit(week.Key) is { } maximum
                    ? Math.Min(week.Value, Math.Max(0, maximum - assignedWeeks.GetValueOrDefault((item.Id, week.Key))))
                    : week.Value);
                if (available < remaining)
                    issues.Add(new("calendar_slots", $"Календарь и недельные пределы позволяют разместить до {available} пар, осталось {remaining}. Проверьте период, интервалы и типы недель.", true));
            }

            if (issues.Count > 0) problems.Add(new(item.Id, workload.SubjectId, remaining, issues.ToArray()));
        }
        return new(input.Workloads.Length, pairsToSchedule, problems.Count(row => row.Issues.Any(issue => issue.Blocking)), problems.ToArray());
    }
}
