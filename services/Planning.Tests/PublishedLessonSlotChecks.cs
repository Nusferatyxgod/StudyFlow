using StudyFlow.Shared;

static class PublishedLessonSlotChecks
{
    internal static void Run()
    {
        var pair = new PublicLesson(7, "ВИС31", "2026-12-08", "10:15", "11:50",
            "Моделирование", "Преподаватель", "1-283", "2026-12-08", WeekType: "15", PairNumber: 2);
        var original = new PreviousLessonSlot(pair.Date, pair.StartsAt, pair.EndsAt);
        (string Start, string End, int Number)[] cases =
        [
            ("08:30", "10:05", 1), ("10:15", "11:50", 2), ("12:00", "13:35", 3),
            ("14:15", "15:50", 4), ("16:00", "17:35", 5), ("17:45", "19:20", 6),
            ("19:30", "21:05", 7)
        ];
        foreach (var (start, end, number) in cases)
        {
            var moved = PublishedLessonSlot.Apply(pair, "2026-12-09", start, end);
            Check(moved == pair with { Date = "2026-12-09", Day = "2026-12-09", StartsAt = start,
                EndsAt = end, WeekType = null, PairNumber = number, MovedFrom = original });
            Check(PublishedLessonSlot.Apply(moved, moved.Date, start, end) == moved);
            Check(PublishedLessonSlot.Apply(moved, pair.Date, pair.StartsAt, pair.EndsAt).MovedFrom ==
                new PreviousLessonSlot(moved.Date, start, end));
        }
        Check(PublishedLessonSlot.Apply(pair, pair.Date, "17:45", "19:20") ==
            pair with { StartsAt = "17:45", EndsAt = "19:20", PairNumber = 6, MovedFrom = original });
        Check(PublishedLessonSlot.Apply(pair, pair.Date, "17:45", "19:15").PairNumber is null);
        Check(PublishedLessonSlot.Apply(pair, pair.Date, pair.StartsAt, pair.EndsAt) == pair);

        static void Check(bool passed)
        {
            if (!passed) throw new Exception("Неверный номер пары или другие поля после переноса.");
        }
    }
}
