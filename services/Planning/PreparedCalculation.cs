// Неизменяемый снимок для повторяемого расчёта. Токены доступа здесь не хранятся.
record CalculationSlot(DateOnly Date, TimeOnly Start, TimeOnly End);
record AssignedWeek(int WorkloadId, DateOnly Week, int Count);
record AssignedDay(int WorkloadId, DateOnly Date);
record PreparedCalculation(WorkloadCalculationInput Request, CalendarItem Calendar, WorkloadItem[] Workloads,
    Dictionary<string, CatalogItem[]> Data, Dictionary<int, int> Assigned, AssignedDay[] AssignedDays,
    AssignedWeek[] Weeks, CalculationSlot[] Slots, OccupiedLesson[] Occupied, UnavailabilityItem[] Blocks);
record CalculationCheckpoint(CalculatedLesson[] Lessons, string[] Warnings);
record ComputedCalculation(WorkloadCalculationSnapshot Snapshot, object Response);
