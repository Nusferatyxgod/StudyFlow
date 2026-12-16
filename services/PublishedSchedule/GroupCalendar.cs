using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using StudyFlow.Shared;

static class GroupCalendar
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public static async Task Get(HttpContext http, NpgsqlDataSource source, CancellationToken ct)
    {
        var groups = http.Request.Query["group"];
        if (groups.Count != 1 || groups[0] is not string group || string.IsNullOrWhiteSpace(group) || group.Length > 150)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { message = "Выберите одну группу." }, ct);
            return;
        }

        // The validator and the events must belong to the same committed publication.
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        long revision;
        DateTime published;
        await using (var version = new NpgsqlCommand("SELECT revision,published_at FROM public_snapshot WHERE singleton=true", connection, tx))
        await using (var row = await version.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                await http.Response.WriteAsJsonAsync(new { message = "Расписание с датами ещё не опубликовано." }, ct);
                return;
            }
            revision = row.GetInt64(0);
            published = row.GetDateTime(1);
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Moscow));
        var calendarId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(group)))[..24];
        var etag = $"\"sf-ics-1-{calendarId}-{revision}-{published.Ticks}-{today.DayNumber}\"";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.ETag = etag;
        if (http.Request.GetTypedHeaders().IfNoneMatch?.Any(x => x.Tag == etag || x.Tag == "*") == true)
        {
            http.Response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        const string sql = """
            SELECT l.payload::text
            FROM public_search_resources r JOIN public_search_lessons l ON l.id=r.lesson_id
            WHERE r.kind='groups' AND r.name=$1 AND l.date_value BETWEEN $2 AND $3
              AND l.payload->>'replacementStatus' IS DISTINCT FROM 'cancelled'
            ORDER BY l.date_value,l.starts_at,l.id
            """;
        await using var command = new NpgsqlCommand(sql, connection, tx);
        command.Parameters.AddWithValue(group);
        command.Parameters.AddWithValue(today.AddDays(-30).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(today.AddDays(365).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(ct);
        http.Response.ContentType = "text/calendar; charset=utf-8";
        http.Response.Headers.ContentDisposition = "inline; filename=\"studyflow.ics\"";

        var output = new StringBuilder();
        Line(output, "BEGIN:VCALENDAR");
        Line(output, "VERSION:2.0");
        Line(output, "PRODID:-//StudyFlow//Group schedule//RU");
        Line(output, "X-WR-CALNAME:StudyFlow · " + Escape(group));
        while (await reader.ReadAsync(ct))
        {
            var lesson = JsonSerializer.Deserialize<PublicLesson>(reader.GetString(0), Json)!;
            var details = new List<string> { group };
            var subgroups = lesson.Participants?.Where(p => p.Group == group && p.Subgroup > 0)
                .Select(p => p.Subgroup).Distinct().Order().ToArray();
            if (subgroups is { Length: > 0 }) details.Add("Подгруппа: " + string.Join(", ", subgroups));
            if (lesson.PairNumber is int pair) details.Add($"Пара №{pair}");
            if (lesson.IsReplacement == true) details.Add("Замена");
            if (lesson.MovedFrom is {} old)
                details.Add($"Перенос: было {old.Date} {old.StartsAt}–{old.EndsAt} (МСК)");

            Line(output, "BEGIN:VEVENT");
            Line(output, $"UID:{calendarId}-{lesson.Id}@studyflow.local");
            Line(output, "DTSTAMP:" + Stamp(published));
            Line(output, "LAST-MODIFIED:" + Stamp(published));
            Line(output, "DTSTART:" + Utc(lesson.Date, lesson.StartsAt));
            Line(output, "DTEND:" + Utc(lesson.Date, lesson.EndsAt));
            Line(output, "SUMMARY:" + Escape(lesson.Subject));
            Line(output, "LOCATION:" + Escape(lesson.Room));
            Line(output, "DESCRIPTION:" + Escape(string.Join("\n", details)));
            Line(output, "END:VEVENT");
            if (output.Length >= 32768)
            {
                await http.Response.WriteAsync(output.ToString(), ct);
                output.Clear();
            }
        }
        // A valid empty feed also removes the last cancelled lesson on the next refresh.
        Line(output, "END:VCALENDAR");
        await http.Response.WriteAsync(output.ToString(), ct);
    }

    static string Stamp(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    static string Utc(string date, string time) => Stamp(TimeZoneInfo.ConvertTimeToUtc(
        DateTime.ParseExact($"{date} {time}", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), Moscow));

    static string Escape(string value) => value.Replace("\\", "\\\\").ReplaceLineEndings("\\n")
        .Replace(";", "\\;").Replace(",", "\\,");

    // RFC 5545 §3.1: 75 octets, not characters; the continuation space counts.
    static void Line(StringBuilder output, string line)
    {
        var bytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (bytes + rune.Utf8SequenceLength > 75)
            {
                output.Append("\r\n ");
                bytes = 1;
            }
            output.Append(rune.ToString());
            bytes += rune.Utf8SequenceLength;
        }
        output.Append("\r\n");
    }
}
