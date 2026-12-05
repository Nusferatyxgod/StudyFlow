using System.Text.Json;

static class RoomTypePreferenceChecks
{
    private static readonly DateOnly Day = new(2040, 9, 3);
    private static readonly TimeOnly Start = new(9, 0), End = new(10, 30);

    public static void Run()
    {
        CatalogItem[] rooms = [
            Room(1, "A: Резерв", "Универсальная", 40, 2, 3),
            Room(2, "B: Лекционная", "Лекционная", 40),
            Room(3, "C: Лаборатория", "Лаборатория", 40, 2),
            Room(4, "D: Компьютерная", "Компьютерная", 40, 4),
            Room(5, "E: Практическая", "Практическая", 40),
            Room(6, "F: Спортивная", "Спортивная", 40),
        ];
        foreach (var (kind, gear, preferred) in new (string, int[], int)[] {
            ("Лекция", [], 2), ("лаб.", [2], 3), ("Лабораторная", [4], 4), ("Практика", [], 5), ("Физическая культура", [], 6),
        })
        {
            var input = Fixture(rooms, kind, gear);
            var outcome = Calculate(input);
            Check(outcome.Snapshot.Placed is [{ RoomTypeMismatch: false } l] && l.RoomId == preferred,
                $"Не выбран подходящий тип аудитории: {kind}");
            Check(!outcome.Snapshot.Warnings.Contains(RoomTypePreference.Warning), "Предупреждение о правильном типе не нужно");
        }

        // A nonpreferred room with the required equipment stays eligible.
        var lectures = Calculate(Fixture(rooms, "Лекция", [3]));
        Check(lectures.Snapshot.Placed is [{ RoomId: 1, RoomTypeMismatch: true }] &&
            lectures.Snapshot.Warnings.Contains(RoomTypePreference.Warning), "Подходящая резервная аудитория не допущена");
        var blockedLab = Fixture(rooms, "Лабораторная", [2]) with {
            Blocks = [new(1, 1, new("rooms", 3, Day, Start, End, "Закрыта"))]
        };
        Check(Calculate(blockedLab).Snapshot.Placed is [{ RoomId: 1, RoomTypeMismatch: true }],
            "Перебор типов не сохранил ограничение недоступности");
        var undersized = Fixture([Room(2, "Лекционная", "Лекционная", 15), Room(1, "Резерв", "Универсальная", 50)], "Лекция", []);
        Check(Calculate(undersized).Snapshot.Placed is [{ RoomId: 1, RoomTypeMismatch: true }],
            "Предпочтительный тип не может обходить вместимость");
        var uncheckedRoom = Room(2, "Лекционная", "Лекционная", 30) with { Capacity = null };
        var uncertain = Fixture([Room(1, "Резерв", "Универсальная", 50), uncheckedRoom], "Лекция", []);
        var checkUncertain = Calculate(uncertain with { Request = uncertain.Request with { AllowUnverifiedCapacity = true } });
        Check(checkUncertain.Snapshot.Placed is [{ RoomId: 1, CapacityUnchecked: false }], "Тип не должен обходить достоверность вместимости");

        // No fabricated fit for specialized equipment, even when the explicit PC reserve is enabled.
        foreach (int missing in new[] { 2, 3 })
        {
            var denied = Calculate(Fixture([Room(1, "Резерв", "Универсальная", 50)], "Лабораторная", [4, missing], computerReserve: true));
            Check(denied.Snapshot.Placed.Length == 0 && denied.Snapshot.Unplaced.Sum(x => x.Count) == 1,
                "Запрещено обходить заявленное химическое/агротехническое оборудование");
        }
        var allowed = Calculate(Fixture([Room(1, "Резерв", "Лекционная", 50, 2)], "Лабораторная", [4, 2], computerReserve: true));
        Check(allowed.Snapshot.Placed is [{ ComputerRoomFallback: true, RoomTypeMismatch: true }] &&
            allowed.Snapshot.Warnings.Contains(ComputerRoomFallback.Warning), "Прежний явный резерв ПК не сохранён");

        var cp = Fixture(rooms, "Лекция", []);
        var window = cp.Slots.Select(s => (s.Date, s.Start, s.End)).ToArray();
        var solved = BoundedScheduleSearch.Find(cp.Workloads, cp.Assigned, window, cp.Calendar.Input, cp.Data,
            cp.Occupied.ToLookup(l => l.Date), cp.Blocks, [], [], [], new GroupGapContext([], []),
            false, false, false, CancellationToken.None);
        Check(solved.Found && solved.Lessons is [{ RoomId: 2, RoomTypeMismatch: false }], "CP-SAT не применил мягкий приоритет");

        var partition = Fixture(rooms, "Лекция", [], count: 203);
        var batch = PartitionedCalculation.Calculate(partition, Guid.NewGuid(), CancellationToken.None, solverSeconds: 30);
        Check(JsonSerializer.SerializeToElement(batch.Response, CalculationJobs.Json).GetProperty("searchMethod").GetString() == "partitioned" &&
            batch.Snapshot.Placed.Length == 203 && batch.Snapshot.Placed.All(p => p.RoomId == 2 && !p.RoomTypeMismatch) &&
            CalculationValidation.Validate(partition, batch.Snapshot.Placed, CancellationToken.None) is null,
            "Разбиение изменило число пар, нарушило ограничения или проигнорировало тип");

        // If two earlier greedy choices already took each other's optimal room, swap in place.
        var swap = Fixture([Room(1, "A", "Лекционная", 50), Room(2, "B", "Практическая", 50)], "Практика", []);
        swap.Data["groups"] = [..swap.Data["groups"], new(2, "Вторая группа", null, 25, [], [])];
        swap.Data["teachers"] = [..swap.Data["teachers"], new(2, "Второй преподаватель", null, null, [], [1])];
        swap = swap with { Workloads = [swap.Workloads[0], new(2, 1, new("Лекция", 1, [new(2, 0)], [2], Day, Day, 1, 90, []))] };
        var pairs = Calculate(swap).Snapshot.Placed.OrderBy(l => l.WorkloadId).ToArray();
        Check(pairs.Length == 2 && pairs[0].RoomId == 2 && pairs[1].RoomId == 1 && pairs.All(l => !l.RoomTypeMismatch),
            "Обмен совместимых комнат не сохранил обе пары");
        Console.WriteLine("Типы аудиторий: обычный, CP-SAT и пакетный расчёт; подходящий тип, запасной тип, вместимость, доступность, строгие хим/агро требования и резерв ПК.");
    }

    private static CatalogItem Room(int id, string name, string type, int capacity, params int[] gear) =>
        new(id, name, capacity, null, gear, [], RoomType: type);
    private static PreparedCalculation Fixture(CatalogItem[] rooms, string kind, int[] gear, bool computerReserve = false, int count = 1)
    {
        var to = Day.AddDays(count - 1);
        return new(new(1, [1], AllowComputerRoomFallback: computerReserve),
            new(1, 1, new("Календарь", Day, to, [], [])),
            [new(1, 1, new(kind, 1, [new(1, 0)], [1], Day, to, count, 90, gear, 7))],
            new() {
                ["subjects"] = [new(1, "Предмет", null, null, [], [])],
                ["groups"] = [new(1, "Группа", null, 20, [], [])],
                ["teachers"] = [new(1, "Преподаватель", null, null, [], [1])],
                ["rooms"] = rooms,
                ["equipment"] = [new(2, "Химическое оборудование", null, null, [], []),
                    new(3, "Агротехническое оборудование", null, null, [], []), new(4, "ПК", null, null, [], [])]
            }, [], [], [], Enumerable.Range(0, count).Select(i => new CalculationSlot(Day.AddDays(i), Start, End)).ToArray(), [], []);
    }
    private static ComputedCalculation Calculate(PreparedCalculation input) =>
        WorkloadCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None);
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}