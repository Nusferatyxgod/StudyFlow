using StudyFlow.Shared;

static class PublishedLessonSlot
{
    // Standard DSTU bell times. Match both boundaries; do not number custom intervals.
    private static int? StandardPairNumber(string starts, string ends) => (starts, ends) switch
    {
        ("08:30", "10:05") => 1,
        ("10:15", "11:50") => 2,
        ("12:00", "13:35") => 3,
        ("14:15", "15:50") => 4,
        ("16:00", "17:35") => 5,
        ("17:45", "19:20") => 6,
        ("19:30", "21:05") => 7,
        _ => null
    };

    internal static PublicLesson Apply(PublicLesson pair, string date, string starts, string ends) =>
        pair with
        {
            Date = date,
            Day = pair.Date == date ? pair.Day : pair.Day == pair.Date ? date : DateOnly.ParseExact(date, "yyyy-MM-dd").ToString("dd.MM.yyyy"),
            StartsAt = starts,
            EndsAt = ends,
            PairNumber = pair.Date == date && pair.StartsAt == starts && pair.EndsAt == ends
                ? pair.PairNumber : StandardPairNumber(starts, ends),
            WeekType = pair.Date == date ? pair.WeekType : null,
            MovedFrom = pair.Date == date && pair.StartsAt == starts && pair.EndsAt == ends
                ? pair.MovedFrom : new PreviousLessonSlot(pair.Date, pair.StartsAt, pair.EndsAt)
        };
}
