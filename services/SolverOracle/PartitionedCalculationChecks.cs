using System.Text.Json;

static class PartitionedCalculationChecks
{
    public static void Run()
    {
        var input = LongWorkload();
        var completed = PartitionedCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, solverSeconds: 30);
        Check(completed.Snapshot.Placed.Length == 251 && completed.Snapshot.Unplaced.Length == 0, "Большая одиночная нагрузка не разделена полностью");
        Check(completed.Snapshot.AssignedCounts![1] == 2 && input.Workloads[0].Input.LessonCount == 253, "Агрегатор изменил исходный объём/назначения");
        Check(completed.Snapshot.Placed.Select(l => l.Number).Order().SequenceEqual(Enumerable.Range(1, 251)), "Номера частей повторяются");
        Check(completed.Snapshot.Placed.All(l => l.Date >= input.Calendar.Input.From.AddDays(2)), "Потеряна исходная занятость");
        var weekly = completed.Snapshot.Placed.GroupBy(l => WorkloadCalculation.WeekStart(l.Date)).ToDictionary(g => g.Key, g => g.Count());
        foreach (var assigned in input.Weeks) weekly[assigned.Week] = weekly.GetValueOrDefault(assigned.Week) + assigned.Count;
        Check(weekly.Values.All(count => count <= 7), "Потерян недельный предел между частями");

        using var cancel = new CancellationTokenSource();
        CalculationCheckpoint? saved = null;
        try
        {
            PartitionedCalculation.Calculate(input, Guid.NewGuid(), cancel.Token, solverSeconds: 30, checkpoint: point => { saved = point; cancel.Cancel(); });
            throw new Exception("Отмена фонового расчёта по частям проигнорирована");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(saved is not null && saved.Lessons.Length == 100, "До отмены не сохранён целостный результат первой части");
        var restored = JsonSerializer.Deserialize<CalculationCheckpoint>(JsonSerializer.Serialize(saved, CalculationJobs.Json), CalculationJobs.Json)!;
        var sizes = new List<int> { restored.Lessons.Length };
        var resumed = PartitionedCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, solverSeconds: 30, resume: restored, checkpoint: p => sizes.Add(p.Lessons.Length));
        Check(resumed.Snapshot.Placed.Length == 251 && sizes.SequenceEqual(sizes.Order()), "Продолжение потеряло найденные пары");
        var exhausted = PartitionedCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, solverSeconds: 0, resume: restored);
        Check(exhausted.Snapshot.Placed.Length == 100 && exhausted.Snapshot.Unplaced.Sum(x => x.Count) == 151, "Истечение бюджета потеряло исходный checkpoint");
        Check(JsonSerializer.SerializeToElement(exhausted.Response, CalculationJobs.Json).GetProperty("partitionReport").GetProperty("budgetExhausted").GetBoolean(), "Нет признака исчерпания бюджета");

        var targets = input.Slots.GroupBy(slot => WorkloadCalculation.WeekStart(slot.Date))
            .Select(week => new WorkloadWeekTarget(week.Key, week.Count())).ToArray();
        var targetInput = input with {
            Workloads = [input.Workloads[0] with { Input = input.Workloads[0].Input with { WeekTargets = targets } }]
        };
        var targeted = PartitionedCalculation.Calculate(targetInput, Guid.NewGuid(), CancellationToken.None, solverSeconds: 30, resume: restored);
        Check(targeted.Snapshot.Placed.Length == 251 && targeted.Snapshot.Unplaced.Length == 0 &&
            CalculationValidation.Validate(targetInput, targeted.Snapshot.Placed, CancellationToken.None) is null,
            "Возобновление большого расчёта нарушило явные недельные объёмы");
        var partial = PartitionedCalculation.Calculate(targetInput, Guid.NewGuid(), CancellationToken.None, solverSeconds: 0, resume: restored);
        var missing = partial.Snapshot.Unplaced.Single().Weeks;
        Check(missing is not null && missing.Sum(week => week.Count) == 151 && missing[0].WeekStart > targets[0].WeekStart,
            "Недельный отчёт не учитывает сохранённые пары и результат до остановки");

        PrioritizeDirectBlockers();
        var conflict = AcrossParts();
        var checkpoints = new List<int>();
        var repaired = PartitionedCalculation.Calculate(conflict, Guid.NewGuid(), CancellationToken.None, solverSeconds: 30, checkpoint: p => checkpoints.Add(p.Lessons.Length));
        var report = JsonSerializer.SerializeToElement(repaired.Response, CalculationJobs.Json).GetProperty("partitionReport");
        Check(repaired.Snapshot.Placed.Length == 201 && repaired.Snapshot.Unplaced.Length == 0 && report.GetProperty("repairImprovements").GetInt32() >= 1,
            "Совместный пересчёт не устранил конфликт между первой и последней частями");
        var first = repaired.Snapshot.Placed.Single(l => l.WorkloadId == 1);
        var last = repaired.Snapshot.Placed.Single(l => l.WorkloadId == 201);
        Check(first.Date == conflict.Calendar.Input.To && last.Date == conflict.Calendar.Input.From, "Перестановка блокирующей пары неверна");
        Check(checkpoints.SequenceEqual(checkpoints.Order()), "Repair опубликовал урезанный промежуточный вариант");
        // Независимая проверка пересечений в объединённом результате.
        var lessons = repaired.Snapshot.Placed;
        for (var i = 0; i < lessons.Length; i++)
        for (var j = i + 1; j < lessons.Length; j++)
        {
            var a = lessons[i]; var b = lessons[j];
            if (a.Date != b.Date || a.StartsAt >= b.EndsAt || b.StartsAt >= a.EndsAt) continue;
            Check(a.TeacherId != b.TeacherId && a.RoomId != b.RoomId && !a.Participants.Any(p => b.Participants.Any(q =>
                p.GroupId == q.GroupId && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup))), "Объединение частей содержит конфликт");
        }
        Console.WriteLine("Разбиение: 251 пара одной нагрузки, исходные назначения/недели, номера, отмена/продолжение, бюджет и межчастная перестановка 201 нагрузки проверены.");
    }

    private static void PrioritizeDirectBlockers()
    {
        var input = AcrossParts();
        var target = input.Workloads.Single(w => w.Id == 201);
        var date = input.Calendar.Input.From;
        var shortSlots = Enumerable.Range(0, 100).Select(i =>
            new CalculationSlot(date, TimeOnly.MinValue.AddMinutes(i * 5), TimeOnly.MinValue.AddMinutes((i + 1) * 5))).ToArray();
        // У этих пар совпадает группа, но ни одна из них не перекрывает
        // единственный подходящий по длительности интервал этого дня.
        var distractors = shortSlots.Select((slot, i) => new CalculatedLesson(1, i + 1, 1, "Демо",
            [new(1, 0)], 1, 2, date, slot.Start, slot.End, [], null, false));
        var direct = new CalculatedLesson(2, 1, 1, "Демо", [new(2, 0)], 2, 1,
            date, new(9, 0), new(10, 30), [], null, false);
        var candidates = input.Slots.Concat(shortSlots).ToLookup(slot => slot.Date);
        var blockers = PartitionedCalculation.RepairBlockers(input, target, distractors.Append(direct).ToArray(), candidates);
        Check(blockers.Length == 100 && blockers[0] == direct,
            "100 совпадений по группе вне подходящего времени вытеснили прямую блокировку аудитории");
        Check(blockers.Skip(1).All(lesson => lesson.EndsAt <= new TimeOnly(9, 0)),
            "Косвенные перестановки должны остаться в ограниченном запасе");
    }

    private static PreparedCalculation LongWorkload()
    {
        var from = new DateOnly(2039, 1, 3); // Понедельник.
        var to = from.AddDays(252);
        var calendar = new CalendarItem(1, 2, new("Длинный период", from, to,
            Enumerable.Range(1, 7).Select(day => new CalendarSlot(day, new(9, 0), new(10, 30))).ToArray(), []));
        var work = new WorkloadItem(1, 3, new("Практика", 1, [new(1, 0)], [1], from, to, 253, 90, [], 7));
        var previous = Enumerable.Range(0, 2).Select(i => new OccupiedLesson("исходный черновик", i + 1,
            from.AddDays(i).ToString("yyyy-MM-dd"), "09:00", "10:30", [new(["groups:id:1"], 0)], ["teachers:id:1"], ["rooms:id:1"])).ToArray();
        return new(new(1, [1]), calendar, [work], new() {
            ["subjects"] = [new(1, "Предмет", null, null, [], [])], ["groups"] = [new(1, "Группа", null, 20, [], [])],
            ["teachers"] = [new(1, "Преподаватель", null, null, [], [1])], ["rooms"] = [new(1, "Аудитория", 30, null, [], [])], ["equipment"] = []
        }, new() { [1] = 2 }, [new(1, from), new(1, from.AddDays(1))], [new(1, WorkloadCalculation.WeekStart(from), 2)],
            Enumerable.Range(0, 253).Select(i => new CalculationSlot(from.AddDays(i), new(9, 0), new(10, 30))).ToArray(), previous, []);
    }

    private static PreparedCalculation AcrossParts()
    {
        var day = new DateOnly(2040, 9, 3);
        var next = day.AddDays(1);
        var workloads = Enumerable.Range(1, 201).Select(id => new WorkloadItem(id, 1, new("Практика", 1,
            [new(id == 201 ? 1 : id, 0)], [id], day, next, 1, 90, [id == 201 ? 1 : id]))).ToArray();
        return new(new(1, workloads.Select(w => w.Id).ToArray()), new(1, 1, new("Две даты", day, next, [], [])), workloads,
            new() {
                ["subjects"] = [new(1, "Предмет", null, null, [], [])],
                ["groups"] = Enumerable.Range(1, 200).Select(id => new CatalogItem(id, $"Группа {id}", null, 20, [], [])).ToArray(),
                ["teachers"] = Enumerable.Range(1, 201).Select(id => new CatalogItem(id, $"Преподаватель {id:D3}", null, null, [], [1])).ToArray(),
                ["rooms"] = Enumerable.Range(1, 200).Select(id => new CatalogItem(id, $"Аудитория {id:D3}", 30, null, [id], [])).ToArray(),
                ["equipment"] = Enumerable.Range(1, 200).Select(id => new CatalogItem(id, $"Оснащение {id}", null, null, [], [])).ToArray()
            }, [], [], [], [new(day, new(9, 0), new(10, 30)), new(next, new(9, 0), new(10, 30))], [],
            [new(1, 1, new("teachers", 201, next, new(9, 0), new(10, 30), "Последняя нагрузка доступна только в первый день"))]);
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
