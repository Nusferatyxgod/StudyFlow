// Регрессии раздельного выбора преподавателя и аудитории; данные вымышлены.
static class FactoredSearchChecks
{
    public static void Run()
    {
        var day = new DateOnly(2034, 9, 4);
        var next = day.AddDays(1);
        var slots = new[] { (day, new TimeOnly(9, 0), new TimeOnly(10, 30)), (next, new TimeOnly(9, 0), new TimeOnly(10, 30)) };
        var data = new Dictionary<string, CatalogItem[]> {
            ["subjects"] = [new(1, "Предмет", null, null, [], [])],
            ["groups"] = [new(1, "Группа", null, 20, [], [])],
            ["teachers"] = [new(1, "Первый", null, null, [], [1]), new(2, "Второй", null, null, [], [1])],
            ["rooms"] = [new(1, "Первая", 30, null, [], []), new(2, "Вторая", 30, null, [], [])],
            ["equipment"] = []
        };
        var calendar = new CalendarInput("Тест", day, next, [], []);
        var flexible = new WorkloadItem(1, 1, new("Практика", 1, [new(1, 0)], [1, 2], day, next, 1, 90, []));
        var fixedWork = new WorkloadItem(2, 1, flexible.Input with { TeacherIds = [1], To = day });
        var seed = new CalculatedLesson(1, 1, 1, "Практика", [new(1, 0)], 1, 1, day, new(9, 0), new(10, 30), []);
        var noOccupancy = Array.Empty<OccupiedLesson>().ToLookup(x => x.Date);
        var checkpoints = new List<CalculationCheckpoint>();
        var rearranged = BoundedScheduleSearch.Find([flexible, fixedWork], [], slots, calendar, data, noOccupancy, [], [], [], [], new([], []),
            false, false, false, CancellationToken.None, seed: [seed], checkpoint: checkpoints.Add);
        if (!rearranged.Found || rearranged.Lessons.Length != 2 || rearranged.Lessons.Single(l => l.WorkloadId == 1).Date != next)
            throw new Exception("Подсказка первого прохода не должна фиксировать пару и мешать полному решению.");

        if (checkpoints.Count == 0 || checkpoints[^1].Lessons.Length != 2) throw new Exception("CP-SAT не отдаёт промежуточные решения.");

        // Преподаватель 1 занят в первый день, аудитория 2 — во второй.
        // Независимые альтернативы обязаны соединиться в допустимые пары.
        var external = new[] {
            new OccupiedLesson("Внешняя", 1, day.ToString("yyyy-MM-dd"), "09:00", "10:30", [], ["teachers:id:1"], ["rooms:id:1"]),
            new OccupiedLesson("Внешняя", 2, next.ToString("yyyy-MM-dd"), "09:00", "10:30", [], ["teachers:id:2"], ["rooms:id:2"])
        };
        var two = flexible with { Input = flexible.Input with { LessonCount = 2 } };
        var combined = BoundedScheduleSearch.Find([two], [], slots, calendar, data, external.ToLookup(x => x.Date), [], [], [], [], new([], []),
            false, false, false, CancellationToken.None);
        if (!combined.Found || combined.Lessons.Length != 2 ||
            !combined.Lessons.Any(l => l.Date == day && l.TeacherId == 2 && l.RoomId == 2) ||
            !combined.Lessons.Any(l => l.Date == next && l.TeacherId == 1 && l.RoomId == 1))
            throw new Exception("Раздельные ресурсы соединены с нарушением внешней занятости.");

        // Насыщенная сохранёнными парами неделя отсекается до перебора ресурсов.
        var nextWeek = day.AddDays(7);
        var weekSlots = new[] { slots[0], (nextWeek, new TimeOnly(9, 0), new TimeOnly(10, 30)) };
        var weekly = flexible with { Input = flexible.Input with { To = nextWeek, LessonCount = 2, MaxPerWeek = 1 } };
        var remaining = BoundedScheduleSearch.Find([weekly], new() { [1] = 1 }, weekSlots, calendar, data, noOccupancy, [],
            new() { [(1, day)] = 1 }, [], [], new([], []), false, false, false, CancellationToken.None);
        if (!remaining.Found || remaining.Lessons.Length != 1 || remaining.Lessons[0].Date != nextWeek || remaining.Diagnostics.EarlyChecks != 2)
            throw new Exception("Ранее сохранённый недельный объём должен исключать заполненную неделю.");

        // 100 времён * 20 преподавателей * 20 аудиторий = 40 000 сочетаний.
        // Раздельная модель проверяет по 2 000 вариантов каждого вида без усечения.
        var longSlots = Enumerable.Range(0, 100).Select(i => (day.AddDays(i), new TimeOnly(9, 0), new TimeOnly(10, 30))).ToArray();
        data["teachers"] = Enumerable.Range(1, 20).Select(i => new CatalogItem(i, $"Преподаватель {i:00}", null, null, [], [1])).ToArray();
        data["rooms"] = Enumerable.Range(1, 20).Select(i => new CatalogItem(i, $"Аудитория {i:00}", 30, null, [], [])).ToArray();
        var large = flexible with { Input = flexible.Input with { TeacherIds = Enumerable.Range(1, 20).ToArray(), To = day.AddDays(99) } };
        var compact = BoundedScheduleSearch.Find([large], [], longSlots, calendar, data, noOccupancy, [], [], [], [], new([], []),
            false, false, false, CancellationToken.None, preferEarlier: true, seed: [seed]);
        if (!compact.Found || compact.Lessons.Length != 1 || compact.LimitReached ||
            compact.Diagnostics.EarlyChecks != 2000 || compact.Diagnostics.CandidatesChecked != 2000 || compact.Diagnostics.CandidatesAccepted != 2000)
            throw new Exception("Декартово произведение ресурсов снова расходует лимит поиска.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            BoundedScheduleSearch.Find([large], [], longSlots, calendar, data, noOccupancy, [], [], [], [], new([], []),
                false, false, false, cancelled.Token);
            throw new Exception("Отменённый поиск продолжился.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("Раздельный выбор ресурсов: перестановка подсказки, внешние конфликты, недельный остаток, 40 000 сочетаний и отмена проверены.");
    }
}
