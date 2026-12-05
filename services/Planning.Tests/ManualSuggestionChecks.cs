using StudyFlow.Shared;

static class ManualSuggestionChecks
{
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static void Run()
    {
        var date = new DateOnly(2026, 12, 7);
        (TimeOnly Start, TimeOnly End)[] slots = [(new(16, 15), new(17, 50)), (new(14, 15), new(15, 50))];
        var request = new SuggestionInput(1, 1, date, [], [1]);
        var data = new Dictionary<string, CatalogItem[]> {
            ["groups"] = [new(1, "Group", null, 30, [], [])],
            ["subjects"] = [new(1, "Programming", null, null, [], [])],
            ["teachers"] = Enumerable.Range(1, 30).Select(i => new CatalogItem(i, $"T{i:D3}", null, null, [], i == 30 ? [2] : [1])).ToArray(),
            ["rooms"] = Enumerable.Range(1, 881).Select(i => new CatalogItem(i, $"R{i:D3}", i <= 2 ? 10 : 35, null, i <= 312 ? [1] : [], [], EquipmentKnown: i != 3)).ToArray(),
            ["equipment"] = [new(1, "ПК", null, null, [], [])]
        };
        var dense = Enumerable.Range(1, 5000).Select(i => new OccupiedLesson("archive", i, "2026-12-07", "14:15", "15:50",
            [new(["groups:id:2"], 0)], ["teachers:id:1"], ["rooms:id:4"], i == 5)).ToArray();
        UnavailabilityItem[] unavailable = [
            new(1, 1, new("teachers", 2, date, new(14, 15), new(15, 50), "")),
            new(2, 1, new("rooms", 5, date.AddDays(-7), new(14, 15), new(15, 50), "", date.AddDays(7), [1])),
            new(3, 1, new("rooms", 6, date.AddDays(-7), new(14, 15), new(15, 50), "", date.AddDays(7), [1], [date])),
        ];
        var found = ManualSuggestionSearch.Find(request, slots, data, dense, unavailable, default);
        Check(found.Options.Length == 50 && found.EligibleRooms == 309 && found.QualifiedTeachers == 29 &&
            found.Options[0] is { TeacherId: 3, RoomId: 6 } && found.Warnings.Length == 1, "Dense search lost a viable slot or bypassed a constraint.");
        var subgroup = dense[0] with { Groups = [new(["groups:id:1"], 2)] };
        var blockedFirst = ManualSuggestionSearch.Find(request, slots, data, [subgroup], unavailable, default);
        Check(blockedFirst.Options.All(p => p.StartsAt == slots[0].Start), "Whole group must not overlap any subgroup.");

        var small = new Dictionary<string, CatalogItem[]>(data) { ["teachers"] = data["teachers"][..4], ["rooms"] = data["rooms"][..12] };
        var model = new ScheduleOccupancy(small);
        var random = new Random(1373);
        for (var n = 0; n < 100; n++)
        {
            var occupied = Enumerable.Range(1, random.Next(0, 15)).Select(i => new OccupiedLesson("fixture", i,
                random.Next(8) == 0 ? "2026-12-08" : "2026-12-07",
                random.Next(2) == 0 ? "13:45" : "15:50", random.Next(2) == 0 ? "17:51" : "16:15",
                [new([random.Next(5) == 0 ? "groups:id:1" : "groups:id:2"], random.Next(3))],
                [$"teachers:id:{random.Next(1, 8)}"], [$"rooms:id:{random.Next(4, 17)}"], random.Next(4) == 0)).ToArray();
            var expected = new List<LessonInput>();
            var warn = false;
            foreach (var slot in slots.OrderBy(x => x.Start))
                foreach (var teacher in small["teachers"])
                    foreach (var room in small["rooms"])
                    {
                        var candidate = new LessonInput(1, teacher.Id, 1, room.Id, date, slot.Start, slot.End, request.EquipmentIds!);
                        if (CatalogClient.Validate(candidate, small) is not null) continue;
                        if (slot.Start == new TimeOnly(14, 15) && (teacher.Id == 2 || room.Id == 5)) continue;
                        var check = ScheduleOccupancy.Validate(model.Manual(new(0, candidate)), null, occupied);
                        if (check.Error is not null) continue;
                        expected.Add(candidate);
                        warn |= check.Warnings.Length != 0;
                    }
            var actual = ManualSuggestionSearch.Find(request, slots, small, occupied, unavailable, default);
            Check(expected.Take(50).SequenceEqual(actual.Options) && warn == (actual.Warnings.Length != 0), $"Indexed search differs from exhaustive search: fixture {n}");
        }
        Console.WriteLine("Manual suggestion search: dense archive, blocked subgroup and 100 exhaustive comparisons passed.");
    }
}
