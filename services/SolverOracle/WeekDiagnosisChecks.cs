static class WeekDiagnosisChecks
{
    internal static void Run()
    {
        var monday = new DateOnly(2038, 9, 6);
        var start = new TimeOnly(9, 0);
        var end = new TimeOnly(10, 30);
        var workload = new WorkloadInput("Практика", 1, [new(1, 1)], [1], monday, monday.AddDays(4), 1, 90, [1],
            WeekTargets: [new(monday, 1)]);
        var data = new Dictionary<string, CatalogItem[]> {
            ["subjects"] = [new(1, "Дисциплина", null, null, [], [])],
            ["groups"] = [new(1, "Группа", null, 20, [], [])],
            ["teachers"] = [new(1, "Преподаватель", null, null, [], [1])],
            ["equipment"] = [new(1, "ПК", null, null, [], [])],
            ["rooms"] = [new(1, "Подходит", 30, null, [1], []), new(2, "Малая", 10, null, [1], []),
                new(3, "Без ПК", 30, null, [], [])]
        };
        var input = new PreparedCalculation(new(1, [1]), new(1, 1, new("Период", monday, monday.AddDays(4), [], [])), [new(1, 1, workload)],
            data, [], [], [], Enumerable.Range(0, 5).Select(day => new CalculationSlot(monday.AddDays(day), start, end)).ToArray(),
            [new("внешняя пара", 7, "2038-09-10", "09:00", "10:30", [new(["groups:id:1"], 0)], [], [])],
            [new(1, 1, new("groups", 1, monday, start, end, "Собрание другой подгруппы", Subgroup: 2)),
             new(2, 1, new("teachers", 1, monday.AddDays(1), start, end, "Заседание")),
             new(3, 1, new("rooms", 1, monday.AddDays(2), start, end, "Ремонт")),
             new(4, 1, new("groups", 1, monday.AddDays(3), start, end, "Проверка группы", Subgroup: 1))]);
        var proposed = new CalculatedLesson(2, 1, 1, "Практика", [new(1, 2)], 1, 1, monday, start, end, [1]);
        var result = new CalculationWeekDiagnosis(input, [proposed]).Check(workload, monday, CancellationToken.None);
        if (result.Checked != 5 || result.LimitReached || result.SetupIssue is not null || result.Suggestions.Length != 0 ||
            result.Rejections.Single(r => r.Kind == "occupied").Count != 2 ||
            !result.Rejections.Single(r => r.Kind == "occupied").Detail.Contains("предложенная нагрузка №2") ||
            result.Rejections.Single(r => r.Kind == "teacherUnavailable").Example.Date != monday.AddDays(1) ||
            result.Rejections.Single(r => r.Kind == "teacherUnavailable").Restriction != new UnavailabilityReference(2, 1) ||
            result.Rejections.Single(r => r.Kind == "occupied").Restriction is not null ||
            result.Rejections.Single(r => r.Kind == "roomUnavailable").Example.Date != monday.AddDays(2) ||
            result.Rejections.Single(r => r.Kind == "groupUnavailable").Example.Date != monday.AddDays(3))
            throw new Exception("Недельная диагностика не соответствует занятости, ресурсам и подгруппам.");
        var free = new CalculationWeekDiagnosis(input, []).Check(workload, monday, CancellationToken.None);
        var alternative = free.Suggestions.Single().Candidate;
        if (alternative.Date != monday || alternative.RoomId != 1 || alternative.CapacityUnchecked)
            throw new Exception("Предложен вариант с неподходящей датой, вместимостью или оснащением.");

        var extendedSlots = Enumerable.Range(0, 5001).Select(_ => new CalculationSlot(monday, start, end)).ToArray();
        var limited = new CalculationWeekDiagnosis(input with { Slots = extendedSlots }, []).Check(workload, monday, CancellationToken.None);
        if (!limited.LimitReached || limited.Checked != 5000 || limited.Suggestions.Length != 1)
            throw new Exception("Неверный предел проверки вариантов.");
        Console.WriteLine("Недельная диагностика: занятость, подгруппы, ограничения ресурсов, свободный вариант и предел проверки подтверждены.");
    }
}
