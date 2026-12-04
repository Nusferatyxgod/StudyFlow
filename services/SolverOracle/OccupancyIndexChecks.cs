using StudyFlow.Shared;

static class OccupancyIndexChecks
{
    public static void Run()
    {
        const string date = "2039-09-05";
        static OccupiedLesson Lesson(int id, string date = "2039-09-05", string from = "09:00", string to = "10:30",
            int teacher = 1, int room = 1, int group = 1, int subgroup = 0, bool uncertain = false) =>
            new("Тест", id, date, from, to, [new([$"groups:id:{group}"], subgroup)], [$"teachers:id:{teacher}"], [$"rooms:id:{room}"], uncertain);
        static void Equivalent(OccupiedLesson candidate, OccupiedLesson? previous, IReadOnlyList<OccupiedLesson> source, OccupancyIndex index)
        {
            var expected = ScheduleOccupancy.Validate(candidate, previous, source);
            var actual = ScheduleOccupancy.Validate(candidate, previous, index.Neighbours(candidate));
            if (expected.Error != actual.Error || !expected.Warnings.SequenceEqual(actual.Warnings))
                throw new Exception($"Индекс занятости изменил результат полного просмотра: {expected.Error} / {actual.Error}");
        }

        // Несопоставленные ресурсы без общих ключей всё равно дают предупреждение.
        var uncertain = Lesson(1, teacher: 99, room: 99, group: 99, uncertain: true);
        var candidate = Lesson(2);
        var index = new OccupancyIndex([uncertain]);
        Equivalent(candidate, null, [uncertain], index);
        if (ScheduleOccupancy.Validate(candidate, null, index.Neighbours(candidate)).Warnings.Length != 1)
            throw new Exception("Индекс потерял предупреждение о несопоставленном ресурсе");
        var adjacent = candidate with { StartsAt = "10:30", EndsAt = "12:00" };
        if (index.Neighbours(adjacent).Length != 0) throw new Exception("Граница интервала должна быть открытой");

        // Одинаковые ID в разных источниках не означают одну и ту же пару.
        var first = Lesson(7) with { Area = "Первый источник", OriginKey = "same" };
        var second = Lesson(7, teacher: 2) with { Area = "Второй источник", OriginKey = "same" };
        var duplicates = new[] { first, second, first };
        index = new(duplicates);
        if (index.Neighbours(candidate).Length != 3) throw new Exception("Индекс схлопнул отдельные строки или повторил запись по числу ключей");
        Equivalent(candidate, null, duplicates, index);
        Equivalent(candidate, first, duplicates, index);

        // Известные подгруппы могут заниматься одновременно; общая группа занимает обе.
        var subgroupOne = Lesson(11, teacher: 11, room: 11, subgroup: 1);
        var subgroupTwo = Lesson(12, teacher: 12, room: 12, subgroup: 2);
        index = new([subgroupOne]);
        Equivalent(subgroupTwo, null, [subgroupOne], index);
        if (ScheduleOccupancy.Validate(subgroupTwo, null, index.Neighbours(subgroupTwo)).Error is not null)
            throw new Exception("Разные подгруппы ошибочно конфликтуют");
        index.Add(subgroupOne with { Id = 13, Groups = [new(["groups:id:1", "groups:id:2"], 0)] });
        if (ScheduleOccupancy.Validate(subgroupTwo, null, index.Neighbours(subgroupTwo)).Error is null)
            throw new Exception("Общая пара перестала блокировать подгруппу");

        // Реальное сопоставление старых подписей: неоднозначное имя даёт несколько ключей,
        // неизвестное имя — label; индекс не должен выбирать только первый ключ.
        var catalog = new Dictionary<string, CatalogItem[]> {
            ["groups"] = [new(1, "Группа", null, 20, [], [])],
            ["teachers"] = [new(1, "Одинаковое имя", null, null, [], []), new(2, "Одинаковое имя", null, null, [], [])],
            ["rooms"] = [new(1, "Аудитория", 20, null, [], [])]
        };
        var model = new ScheduleOccupancy(catalog);
        var aliased = model.Published("Старый снимок", new PublicLesson(20, "Группа", "Понедельник", "09:00", "10:30", "Предмет", " одинаковое имя ", "Аудитория", date));
        var unknown = model.Published("Другой снимок", new PublicLesson(21, "Иная группа", "Понедельник", "09:00", "10:30", "Предмет", " неизвестный ", "Иная аудитория", date));
        var aliasSource = new[] { aliased, unknown };
        index = new(aliasSource);
        var secondTeacher = Lesson(22, teacher: 2, room: 80, group: 80);
        Equivalent(secondTeacher, null, aliasSource, index);
        if (ScheduleOccupancy.Validate(secondTeacher, null, index.Neighbours(secondTeacher)).Error is null)
            throw new Exception("Потерян второй ID неоднозначного преподавателя");
        var matchingUnknown = candidate with { Teachers = ["teachers:label:НЕИЗВЕСТНЫЙ"], Groups = [], Rooms = [] };
        Equivalent(matchingUnknown, null, aliasSource, index);

        // Сравнение с независимым полным просмотром, включая previous и порядок причин.
        var random = new Random(40319);
        var source = new List<OccupiedLesson>();
        index = new([]);
        OccupiedLesson RandomLesson(int id)
        {
            var hour = random.Next(8, 17);
            return Lesson(id, date: random.Next(3) == 0 ? "2039-09-06" : date,
                from: $"{hour:00}:00", to: $"{hour + random.Next(1, 3):00}:00",
                teacher: random.Next(1, 20), room: random.Next(1, 30), group: random.Next(1, 25), subgroup: random.Next(3), uncertain: random.Next(7) == 0);
        }
        for (var i = 0; i < 300; i++)
        {
            var lesson = RandomLesson(i % 40);
            if (i % 9 == 0) lesson = lesson with { Teachers = [.. lesson.Teachers, $"teachers:id:{random.Next(1, 20)}"] };
            source.Add(lesson); index.Add(lesson);
            for (var j = 0; j < 5; j++)
            {
                var probe = RandomLesson(1000 + j);
                Equivalent(probe, null, source, index);
                Equivalent(probe, RandomLesson(2000 + j), source, index);
            }
        }

        // У большого дня несвязанные известные ресурсы не попадают в проверку пары.
        var many = Enumerable.Range(1, 10000).Select(i => Lesson(i, teacher: i, room: i, group: i)).ToArray();
        index = new(many);
        var neighbours = index.Neighbours(Lesson(10001, teacher: 9000, room: 9000, group: 9000));
        if (index.Count != 10000 || neighbours.Length != 1 || neighbours[0].Id != 9000)
            throw new Exception("Индекс выполняет полный просмотр известных несвязанных ресурсов");
        Console.WriteLine("Индекс занятости: 3000 сравнений с полным просмотром, неоднозначные ключи, предупреждения, подгруппы, дубликаты и отбор из 10 000 пар проверены.");
    }
}
