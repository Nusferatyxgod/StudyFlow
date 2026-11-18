static class CalculationValidationChecks
{
    internal static void Run()
    {
        var day = new DateOnly(2034, 9, 4);
        var calendar = new CalendarItem(1, 1, new("Проверка", day, day.AddDays(7),
            [new(1, new(9, 0), new(10, 30)), new(2, new(9, 0), new(10, 30))], [],
            [new(day, "A"), new(day.AddDays(7), "B")]));
        var first = new WorkloadItem(1, 1, new("Практика", 1, [new(1, 1)], [1], day, day.AddDays(7), 3, 90, [1], 2));
        var second = new WorkloadItem(2, 1, first.Input with { Participants = [new(1, 2)], TeacherIds = [2] });
        var data = new Dictionary<string, CatalogItem[]> {
            ["subjects"] = [new(1, "Предмет", null, null, [], [])],
            ["groups"] = [new(1, "Группа", null, 20, [], []), new(2, "Другая группа", null, 15, [], [])],
            ["teachers"] = [new(1, "Первый", null, null, [], [1]), new(2, "Второй", null, null, [], [1])],
            ["rooms"] = [new(1, "Первая", 30, null, [1], []), new(2, "Вторая", 30, null, [1], [])],
            ["equipment"] = [new(1, "Оснащение", null, null, [], [])]
        };
        var input = new PreparedCalculation(new(1, [1, 2]), calendar, [first, second], data, [], [], [],
            [new(day, new(9, 0), new(10, 30)), new(day.AddDays(1), new(9, 0), new(10, 30)), new(day.AddDays(7), new(9, 0), new(10, 30))], [], []);
        var one = new CalculatedLesson(1, 1, 1, "Практика", [new(1, 1)], 1, 1, day, new(9, 0), new(10, 30), [1], "A");
        var two = one with { WorkloadId = 2, Participants = [new(1, 2)], TeacherId = 2, RoomId = 2 };
        void Valid(PreparedCalculation prepared, params CalculatedLesson[] lessons)
        {
            if (CalculationValidation.Validate(prepared, lessons, CancellationToken.None) is { } error)
                throw new Exception("Отвергнут допустимый общий вариант: " + error);
        }
        void Invalid(PreparedCalculation prepared, string reason, params CalculatedLesson[] lessons)
        {
            var error = CalculationValidation.Validate(prepared, lessons, CancellationToken.None);
            if (error is null || !error.Contains(reason, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"Ожидалось нарушение '{reason}', получено: {error ?? "допустимый результат"}");
        }
        Valid(input); // Частичный результат, включая пустой, разрешён.
        Valid(input, one, two); // Две разные подгруппы не блокируют друг друга.
        Invalid(input, "номер", one, one);
        Invalid(input, "номер", one with { Number = 0 });
        Invalid(input, "неизвестная нагрузка", one with { WorkloadId = 99 });
        Invalid(input, "состав", one with { SubjectId = 2 });
        Invalid(input, "состав", one with { Kind = "Лекция" });
        Invalid(input, "состав", one with { Participants = [new(1, 1), new(1, 1)] });
        Invalid(input, "состав", one with { EquipmentIds = [] });
        Invalid(input, "ресурсы", one with { TeacherId = 2 });
        Invalid(input, "ресурсы", one with { RoomId = 99 });
        var noQualification = new Dictionary<string, CatalogItem[]>(data) { ["teachers"] = [data["teachers"][0] with { SubjectIds = [] }, data["teachers"][1]] };
        Invalid(input with { Data = noQualification }, "ресурсы", one);
        var noEquipment = new Dictionary<string, CatalogItem[]>(data) { ["rooms"] = [data["rooms"][0] with { EquipmentKnown = false }, data["rooms"][1]] };
        Invalid(input with { Data = noEquipment }, "ресурсы", one);
        Invalid(input, "дата или время", one with { StartsAt = new(9, 5), EndsAt = new(10, 35) });
        Invalid(input, "дата или время", one with { EndsAt = new(10, 29) });
        Invalid(input, "дата или время", one with { Date = day.AddDays(8) });
        Invalid(input, "дата или время", one with { WeekLabel = "B" });
        Invalid(input with { Calendar = calendar with { Input = calendar.Input with { ExcludedDates = [day] } } }, "дата или время", one);
        Invalid(input with { Workloads = [first with { Input = first.Input with { WeekLabels = ["B"] } }, second] }, "дата или время", one);
        var alreadyAssigned = input with { Assigned = new() { [1] = 1 }, Weeks = [new(1, day, 1)] };
        Valid(alreadyAssigned, one);
        Invalid(alreadyAssigned, "недельный предел", one, one with { Number = 2, Date = day.AddDays(1) });
        var full = input with { Assigned = new() { [1] = 3 } };
        Invalid(full, "номер", one);
        var wholeGroup = second with { Input = second.Input with { Participants = [new(1, 0)] } };
        Invalid(input with { Workloads = [first, wholeGroup] }, "пересечение", one, two with { Participants = [new(1, 0)] });
        var sharedTeacher = second with { Input = second.Input with { TeacherIds = [1] } };
        Invalid(input with { Workloads = [first, sharedTeacher] }, "пересечение", one, two with { TeacherId = 1 });
        Invalid(input, "пересечение", one, two with { RoomId = 1 });
        var external = new OccupiedLesson("Внешнее", 17, day.ToString("yyyy-MM-dd"), "09:00", "10:30", [], ["teachers:id:1"], [], true);
        Invalid(input with { Occupied = [external] }, "пересечение", one);
        Valid(input with { Occupied = [external with { StartsAt = "10:30", EndsAt = "12:00" }] }, one);
        var blocked = new UnavailabilityItem(1, 1, new("teachers", 1, day, new(9, 0), new(10, 30), "Проверка"));
        Invalid(input with { Blocks = [blocked] }, "недоступен", one);
        var subgroupBlock = blocked with { Input = blocked.Input with { Kind = "groups", Subgroup = 2 } };
        Valid(input with { Blocks = [subgroupBlock] }, one);
        Invalid(input with { Blocks = [subgroupBlock] }, "недоступна", two);
        var unknownData = new Dictionary<string, CatalogItem[]>(data) { ["groups"] = [data["groups"][0] with { StudentCount = null }, data["groups"][1]] };
        var uncheckedInput = input with { Request = input.Request with { AllowUnverifiedCapacity = true }, Data = unknownData };
        Valid(uncheckedInput, one with { CapacityUnchecked = true });
        Invalid(uncheckedInput, "вместимости", one);
        Invalid(input with { Data = unknownData }, "вместимости", one with { CapacityUnchecked = true });
        Invalid(input, "вместимости", one with { CapacityUnchecked = true });
        var tooSmall = new Dictionary<string, CatalogItem[]>(data) { ["rooms"] = [data["rooms"][0] with { Capacity = 10 }, data["rooms"][1]] };
        Invalid(input with { Request = input.Request with { AllowUnverifiedCapacity = true }, Data = tooSmall }, "вместимости", one);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try { CalculationValidation.Validate(input, [one], cancellation.Token); throw new Exception("Валидация проигнорировала отмену"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Объединённый результат: нагрузка, календарь, квалификация, вместимость, недельный остаток, недоступность и глобальные конфликты проверены.");
    }
}
