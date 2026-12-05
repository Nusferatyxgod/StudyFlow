using StudyFlow.Shared;

record HistoricalPublicChange(PublicLesson? Before, PublicLesson? After);

static class PublishedHistory
{
    internal const string Query = """
        WITH RECURSIVE history AS (
            SELECT revision,(payload->>'baseRevision')::bigint AS base_revision FROM publications WHERE revision=$1
            UNION ALL
            SELECT previous.revision,(previous.payload->>'baseRevision')::bigint
            FROM history current
            JOIN publications previous ON previous.revision=current.base_revision
            WHERE previous.revision<current.revision
        )
        SELECT changes.before_lesson::text,changes.after_lesson::text
        FROM history
        JOIN publications edited ON edited.revision=history.revision
        JOIN publications previous ON previous.revision=history.base_revision
        CROSS JOIN LATERAL (
            SELECT before_row.lesson AS before_lesson,after_row.lesson AS after_lesson
            FROM jsonb_array_elements(previous.payload->'lessons') before_row(lesson)
            FULL JOIN jsonb_array_elements(edited.payload->'lessons') after_row(lesson)
                ON before_row.lesson->>'id'=after_row.lesson->>'id'
            WHERE before_row.lesson IS DISTINCT FROM after_row.lesson
        ) changes
        WHERE edited.payload->>'publicationKind' IN ('single-correction','live-changes')
            AND NOT edited.payload ? 'protectedOrigins'
        ORDER BY edited.revision
        """;

    internal static ScheduleSnapshot Recover(ScheduleSnapshot current, IEnumerable<HistoricalPublicChange> changes)
    {
        var protectedOrigins = new HashSet<string>(StringComparer.Ordinal);
        var cancelled = new Dictionary<int, PublicLesson>();
        foreach (var change in changes)
        {
            var origin = change.Before?.OriginKey;
            if (!string.IsNullOrWhiteSpace(origin)) protectedOrigins.Add(origin);
            if (change.After is {} after) cancelled.Remove(after.Id);
            else if (change.Before is {} before) cancelled[before.Id] = before;
        }
        foreach (var lesson in current.CancelledLessons ?? []) cancelled[lesson.Id] = lesson;
        protectedOrigins.UnionWith(current.ProtectedOrigins ?? []);
        protectedOrigins.UnionWith(cancelled.Values.Select(l => l.OriginKey).OfType<string>().Where(key => !string.IsNullOrWhiteSpace(key)));
        var activeIds = current.Lessons.Select(l => l.Id).ToHashSet();
        var activeOrigins = current.Lessons.Select(l => l.OriginKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var removed = cancelled.Values.Where(l => !activeIds.Contains(l.Id) &&
            (l.OriginKey is null || !activeOrigins.Contains(l.OriginKey))).ToArray();
        return current with { ProtectedOrigins = protectedOrigins.ToArray(), CancelledLessons = removed };
    }
}
