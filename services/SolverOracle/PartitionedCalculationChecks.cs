using System.Text.Json;

static class PartitionedCalculationChecks
{
    public static void Run()
    {
        CheckSequentialDaySpread();
        CheckGroupGapIndex();
        CheckScheduleCompaction();
        CheckCalculationReadiness();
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

    private static void CheckSequentialDaySpread()
    {
        var input = LongWorkload();
        var monday = input.Calendar.Input.From;
        var tuesday = monday.AddDays(1);
        var wednesday = monday.AddDays(2);
        var workload = input.Workloads.Single();
        input = input with
        {
            Calendar = input.Calendar with { Input = input.Calendar.Input with { To = wednesday } },
            Workloads = [workload with { Input = workload.Input with { To = wednesday, LessonCount = 4, WeekTargets = [new(monday, 4)] } }],
            Assigned = new() { [workload.Id] = 1 },
            AssignedDays = [new(workload.Id, monday)],
            Weeks = [new(workload.Id, monday, 1)],
            Occupied = [input.Occupied[0]],
            Slots = [
                new(monday, new(9, 0), new(10, 30)),
                new(monday, new(10, 45), new(12, 15)),
                new(monday, new(13, 0), new(14, 30)),
                new(tuesday, new(9, 0), new(10, 30)),
                new(wednesday, new(9, 0), new(10, 30))
            ],
            Blocks = [new(1, 1, new("teachers", 1, tuesday, new(9, 0), new(10, 30), "Преподаватель недоступен"))]
        };
        DateOnly[] FirstPassDates(bool spread)
        {
            var dates = new List<DateOnly>();
            WorkloadCalculation.Calculate(input with { Request = input.Request with { SpreadAcrossDays = spread } },
                Guid.NewGuid(), CancellationToken.None, progress: step =>
                {
                    if (step is { Phase: "sequential_placed", Pass: 1, Lesson: {} lesson }) dates.Add(lesson.Date);
                });
            return dates.ToArray();
        }
        Check(FirstPassDates(true).SequenceEqual([wednesday, monday, monday]),
            "Первый проход должен предпочесть свободный новый день и допустить повтор, когда новых дней не осталось");
        Check(FirstPassDates(false).SequenceEqual([monday, monday, wednesday]),
            "Без пожелания о распределении первый проход должен сохранять порядок календаря");
    }

    private static void CheckGroupGapIndex()
    {
        var date = new DateOnly(2039, 1, 3);
        var slots = Enumerable.Range(0, 70).Select(index => (
            Date: date, Start: new TimeOnly(8, 0).AddMinutes(5 * index),
            End: new TimeOnly(8, 0).AddMinutes(5 * (index + 1)))).ToArray();
        var context = new GroupGapContext(new() { [1] = [1, 2] },
            [(1, 1, date, slots[0].Start), (1, 1, date, slots[^1].Start), (1, 2, date, slots[1].Start)]);
        var index = new GroupGapIndex(slots, context);
        var overlaps = index.Cover(date, slots[1].Start.AddMinutes(2), slots[2].Start.AddMinutes(2));
        Check(index.Score([(1, 1)], date, overlaps) == (-2, 1) && index.Score([(1, 2)], date, overlaps) == (0, 1),
            "Окна считаются по подгруппам, включая частично занятые интервалы и дни с более чем 64 интервалами");
        index.Add([(1, 1)], date, overlaps);
        Check(index.Score([(1, 1)], date, overlaps) == (0, 1), "Следующая пара должна учитывать уже закрытые окна");

        var input = LongWorkload();
        var nextDay = date.AddDays(1);
        var workload = input.Workloads.Single();
        input = input with
        {
            Request = input.Request with { MinimizeGroupGaps = true },
            Calendar = input.Calendar with { Input = input.Calendar.Input with { To = nextDay } },
            Workloads = [workload with { Input = workload.Input with { To = nextDay, LessonCount = 1 } }],
            Assigned = [], AssignedDays = [], Weeks = [],
            Occupied = [input.Occupied[1]],
            Slots = [
                new(date, new(9, 0), new(10, 30)),
                new(nextDay, new(9, 0), new(10, 30)),
                new(nextDay, new(10, 45), new(12, 15))
            ]
        };
        var joined = WorkloadCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None).Snapshot.Placed.Single();
        Check(joined.Date == nextDay && joined.StartsAt == new TimeOnly(10, 45),
            "При одинаковом числе окон новая пара должна примыкать к существующей");
        var distributed = WorkloadCalculation.Calculate(input with { Request = input.Request with { SpreadGroupDays = true } },
            Guid.NewGuid(), CancellationToken.None).Snapshot.Placed.Single();
        Check(distributed.Date == date, "Пожелание распределить дни группы должно отключать предпочтение занятого дня");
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

    private static void CheckCalculationReadiness()
    {
        var input = LongWorkload();
        var first = input.Calendar.Input.From;
        var original = input.Workloads.Single().Input;
        var workload = original with { LessonCount = 2, WeekTargets = [new(first, 2)] };
        var data = input.Data.ToDictionary(entry => entry.Key, entry => entry.Value);
        data["groups"] = [data["groups"][0] with { StudentCount = null }];
        input = input with
        {
            Workloads = [new(1, 1, workload with { TeacherIds = [] }), new(2, 1, workload)],
            Request = input.Request with { WorkloadIds = [1, 2] },
            Data = data, Assigned = new() { [1] = 1 }, AssignedDays = [], Weeks = [new(1, first, 1)],
            Slots = [input.Slots[0]]
        };
        var strict = CalculationReadiness.Check(input, CancellationToken.None);
        Check(strict.CheckedWorkloads == 2 && strict.PairsToSchedule == 3 && strict.BlockedWorkloads == 2,
            "Проверка готовности должна учитывать сохранённые пары и обе проблемные записи");
        var firstIssues = strict.WorkloadsWithIssues.Single(item => item.WorkloadId == 1).Issues;
        var secondIssues = strict.WorkloadsWithIssues.Single(item => item.WorkloadId == 2).Issues;
        Check(firstIssues.Select(issue => issue.Code).SequenceEqual(["no_teachers", "unverified_capacity"]) &&
            secondIssues.Any(issue => issue.Code == "week_slots" && issue.WeekStart == first && issue.Blocking),
            "Недельный остаток и отсутствующие преподаватели должны диагностироваться независимо");
        Check(firstIssues[0].CatalogTarget is { Kind: "subjects", EntryIds: [1] } &&
            firstIssues[1].CatalogTarget is { Kind: "groups", EntryIds: [1] },
            "Замечания должны открывать точную дисциплину и группу с неизвестной численностью");
        var preview = CalculationReadiness.Check(input with { Request = input.Request with { AllowUnverifiedCapacity = true } }, CancellationToken.None);
        Check(preview.WorkloadsWithIssues.All(item => item.Issues.Single(issue => issue.Code == "unverified_capacity").Blocking == false) &&
            preview.BlockedWorkloads == 2, "Предварительный режим меняет только строгость проверки вместимости");

        data["groups"] = [data["groups"][0] with { StudentCount = 20 }];
        var room = data["rooms"][0];
        data["rooms"] = [room with { Capacity = null }, room with { Id = 2, Capacity = 10 }];
        var rooms = CalculationReadiness.Check(input, CancellationToken.None);
        Check(rooms.WorkloadsWithIssues.All(item => item.Issues.Single(issue => issue.Code == "unverified_capacity")
            .CatalogTarget is { Kind: "rooms", EntryIds: [1] }), "Ссылка на вместимость должна исключать заведомо малую аудиторию");

        data["rooms"] = [room with { Capacity = 10 }];
        var noRooms = CalculationReadiness.Check(input, CancellationToken.None);
        Check(noRooms.WorkloadsWithIssues.All(item => item.Issues.Single(issue => issue.Code == "no_rooms")
            .CatalogTarget is { Kind: "rooms", EntryIds: null }), "При отсутствии подходящих аудиторий открывается весь справочник");
    }

    private static void CheckScheduleCompaction()
    {
        var input = LongWorkload();
        var monday = input.Calendar.Input.From;
        var tuesday = monday.AddDays(1);
        var workload = input.Workloads.Single() with
        {
            Input = input.Workloads.Single().Input with { To = tuesday, LessonCount = 1, WeekTargets = [new(monday, 1)] }
        };
        input = input with
        {
            Request = input.Request with { WorkloadIds = [1, 2], MinimizeGroupGaps = true, SpreadAcrossDays = true },
            Calendar = input.Calendar with { Input = input.Calendar.Input with { To = tuesday } },
            Workloads = [workload, workload with { Id = 2 }],
            Assigned = [], AssignedDays = [], Weeks = [], Occupied = [],
            Slots = [
                new(monday, new(9, 0), new(10, 30)),
                new(tuesday, new(9, 0), new(10, 30)),
                new(tuesday, new(10, 45), new(12, 15)),
                new(tuesday, new(13, 0), new(14, 30))
            ]
        };
        CalculatedLesson Lesson(int id, DateOnly date) => new(id, 1, 1, "Практика", [new(1, 0)], 1, 1,
            date, new(9, 0), new(10, 30), []);
        var initial = new[] { Lesson(1, monday), Lesson(2, tuesday) };
        var compacted = ScheduleCompaction.Compact(input, initial, CancellationToken.None);
        Check(compacted.Moves == 1 && compacted.Lessons[0].Date == tuesday && compacted.Lessons[0].StartsAt == new TimeOnly(10, 45) &&
            CalculationValidation.Validate(input, compacted.Lessons, CancellationToken.None) is null &&
            CalculationQuality.Measure(input, compacted.Lessons, CancellationToken.None) == new CalculationQuality(0, 0),
            "Уплотнение должно соединить одиночные дни без окон и сохранить недельный объём");
        var block = new UnavailabilityItem(1, 1,
            new("teachers", 1, tuesday.AddDays(-7), new(10, 45), new(12, 15), "Периодический запрет", Until: tuesday, Weekdays: [2]));
        Check(ScheduleCompaction.Compact(input with { Blocks = [block] }, initial, CancellationToken.None).Moves == 0,
            "Уплотнение должно учитывать повторяющуюся недоступность и отказ от нового окна");
        Check(ScheduleCompaction.Compact(input with { Request = input.Request with { PreferEarlier = true } }, initial, CancellationToken.None).Moves == 0,
            "Уплотнение должно сохранять пожелание раннего начала");
        var alreadyPlaced = Lesson(1, tuesday) with { StartsAt = new(13, 0), EndsAt = new(14, 30) };
        var assigned = input with
        {
            Workloads = [workload with { Input = workload.Input with { LessonCount = 2, WeekTargets = [new(monday, 2)] } }, input.Workloads[1]],
            Assigned = new() { [1] = 1 }, AssignedDays = [new(1, tuesday)], Weeks = [new(1, monday, 1)],
            Occupied = [WorkloadCalculation.ToOccupancy("сохранённая пара", 1, alreadyPlaced)]
        };
        Check(ScheduleCompaction.Compact(assigned, initial, CancellationToken.None).Moves == 0,
            "Уплотнение не должно лишать нагрузку нового дня, если в целевом дне для неё уже сохранена пара");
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
