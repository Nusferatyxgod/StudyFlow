using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class ExcelScheduleImport
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private record ScheduleRow(ExcelScheduleSheet.Row Row, string Code, string Group, int Subgroup, LessonFields Fields);
    private record LessonFields(DateOnly Date, TimeOnly Start, TimeOnly End, string Subject, string Kind,
        string Teacher, string Room, string? Week, int Number, bool Replacement);

    internal static (ImportDocument Document, byte[] Archive) Parse(byte[] bytes, string fileName, CancellationToken ct, ExcelScheduleSheet.Options? options = null)
    {
        var sheet = ExcelScheduleSheet.Read(bytes, ct, options);
        var parsed = new List<ScheduleRow>();
        var errors = new List<string>();
        foreach (var row in sheet.Rows)
        {
            if (errors.Count >= 20) break;
            ct.ThrowIfCancellationRequested();
            try { parsed.Add(ParseRow(row, sheet.Date1904)); }
            catch (InvalidDataException ex) { errors.Add(ex.Message); }
        }
        if (errors.Count > 0) throw new InvalidDataException(string.Join("\n", errors));

        string ExternalId(string kind, string name) => $"excel:{kind}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))}";
        var groups = parsed.Select(row => row.Group).Distinct().Order(StringComparer.Ordinal)
            .Select((name, index) => new SourceGroup(index + 1, name, 0, "", "", 0, ExternalId("groups", name))).ToArray();
        var groupIds = groups.ToDictionary(group => group.Name, group => group.Id);
        var lessons = new List<ImportedLesson>();
        foreach (var set in parsed.GroupBy(row => (row.Code, UnsharedRow: row.Code.Length == 0 ? row.Row.Number : 0)))
        {
            ct.ThrowIfCancellationRequested();
            var first = set.First();
            var f = first.Fields;
            var lineNumbers = set.Select(row => row.Row.Number).ToArray();
            if (set.Any(row => row.Fields != f))
                throw new InvalidDataException($"Строки {string.Join(", ", lineNumbers.Take(10))}: у общей пары «{first.Code}» расходятся дата, время или поля занятия.");
            var participants = set.Select(row => new Participant(groupIds[row.Group], row.Group, row.Subgroup)).ToArray();
            if (participants.Distinct().Count() != participants.Length ||
                participants.GroupBy(p => p.SourceGroupId).Any(group => group.Count() > 1 && group.Any(p => p.Subgroup == 0)))
                throw new InvalidDataException($"Строки {string.Join(", ", lineNumbers.Take(10))}: в общей паре повторяется группа или подгруппа.");
            var source = JsonSerializer.SerializeToElement(new {
                sheet = sheet.Name, rows = set.Select(row => new {
                    row = row.Row.Number, subgroup = row.Subgroup, cells = row.Row.SourceCells.ToDictionary(cell => cell.Key, cell => cell.Value.Value)
                }), lessonType = new { code = f.Kind == "Не определён" ? null : f.Kind, label = f.Kind },
                teacherIds = Array.Empty<int>(), replacement = new { status = f.Replacement ? "replaced" : "none" },
                sharedLesson = new { status = participants.Length > 1 ? "sourceConfirmed" : "single" }
            }, DgtuImport.Json);
            lessons.Add(new(first.Row.Number, f.Date.ToString("yyyy-MM-dd", Invariant), f.Start.ToString("HH:mm", Invariant),
                f.End.ToString("HH:mm", Invariant), f.Subject, f.Subject, f.Kind, null, f.Teacher, f.Room,
                0, f.Week, f.Number, f.Replacement, participants, lineNumbers, lineNumbers.Select(n => (long)n).ToArray(),
                ExternalTeacherKey: f.Teacher.Length == 0 ? null : ExternalId("teachers", f.Teacher),
                ExternalRoomKey: f.Room.Length == 0 ? null : ExternalId("rooms", f.Room),
                ExternalSubjectKey: ExternalId("subjects", f.Subject), Source: source, StreamConfirmed: participants.Length > 1));
        }
        var datasetId = Convert.ToHexString(SHA256.HashData(bytes));
        var metadata = JsonSerializer.SerializeToElement(new {
            sourceFormat = DgtuImport.ExcelSourceFormat, sourceFile = fileName, sourceSheet = sheet.Name, headerRow = sheet.HeaderRow, academicYear = (string?)null, datasetId, timezone = "Europe/Moscow",
            dateRange = new { from = lessons.Min(lesson => lesson.Date), to = lessons.Max(lesson => lesson.Date) }
        }, DgtuImport.Json);
        var missingTeacher = parsed.Count(row => row.Fields.Teacher.Length == 0);
        var missingRoom = parsed.Count(row => row.Fields.Room.Length == 0);
        var warnings = new List<string>();
        if (missingTeacher > 0) warnings.Add($"Строк без преподавателя: {missingTeacher}. Уточните назначения.");
        if (missingRoom > 0) warnings.Add($"Строк без аудитории: {missingRoom}. Уточните назначения.");
        var archive = new Dictionary<string, byte[]> { ["schedule.xlsx"] = bytes };
        if (options is not null)
            archive["excel-mapping.json"] = JsonSerializer.SerializeToUtf8Bytes(new {
                sheet = sheet.Name, headerRow = sheet.HeaderRow, columns = options.Mapping?.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value)
            }, DgtuImport.Json);
        void AddCatalog(string kind, IEnumerable<string> names, string label)
        {
            var items = names.Where(name => name.Length > 0).Distinct().Order(StringComparer.Ordinal)
                .Select(name => new Dictionary<string, string> { ["id"] = ExternalId(kind, name), [label] = name }).ToArray();
            if (items.Length > 0)
                archive[kind + ".json"] = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = "0.1", datasetId, entityType = kind, items });
        }
        AddCatalog("groups", groups.Select(group => group.Name), "name");
        AddCatalog("subjects", lessons.Select(lesson => lesson.Subject), "name");
        AddCatalog("teachers", lessons.Select(lesson => lesson.Teacher), "displayName");
        AddCatalog("rooms", lessons.Select(lesson => lesson.Room), "label");
        return (new(metadata, groups, lessons.ToArray(), [], warnings.ToArray()), JsonDatasetImport.Pack(archive));
    }

    private static ScheduleRow ParseRow(ExcelScheduleSheet.Row row, bool date1904)
    {
        InvalidDataException Error(string message) => new($"Строка {row.Number}: {message}");
        ExcelScheduleSheet.Cell Cell(string name) => row.Cells.GetValueOrDefault(name) ?? new("");
        string Field(string name) => Cell(name).Value.Trim();
        int Number(string name, int limit)
        {
            var text = Field(name);
            if (text.Length == 0) return 0;
            return int.TryParse(text, NumberStyles.None, Invariant, out var n) && n <= limit
                ? n : throw Error($"«{name}» — целое число от 0 до {limit}.");
        }

        var date = ExcelScheduleSheet.Date(Cell("Дата"), date1904);
        if (date is not { Year: >= 2000 and <= 2100 }) throw Error("укажите дату с годом, например 07.09.2026.");
        var start = ExcelScheduleSheet.Time(Cell("Начало"));
        var end = ExcelScheduleSheet.Time(Cell("Конец"));
        if (start is null || end is null || start >= end) throw Error("укажите корректное начало и конец пары в формате ЧЧ:ММ.");
        var group = Field("Группа");
        var subject = Field("Дисциплина");
        if (group.Length == 0 || subject.Length == 0) throw Error("заполните группу и дисциплину.");
        var kind = Field("Вид занятия") switch {
            "" => "Не определён",
            var label => label.ToLowerInvariant() switch {
                "лекция" or "лек" => "лек",
                "практика" or "практическое занятие" or "пр" => "пр",
                "лабораторная" or "лабораторная работа" or "лаб" => "лаб",
                "экзамен" or "экз" => "экз",
                "зачёт" or "зачет" or "зач" => "зач",
                _ => label,
            }
        };
        var room = Field("Аудитория");
        if (room.Length > 0) room = string.Join(" / ", new[] { Field("Площадка"), Field("Корпус"), room }.Where(part => part.Length > 0));
        var replacement = Field("Замена").ToLowerInvariant() switch {
            "" or "0" or "нет" or "false" => false,
            "1" or "да" or "true" => true,
            _ => throw Error("для замены укажите «да» или «нет».")
        };
        var week = Field("Тип недели");
        var code = Field("Код общей пары");
        if (new[] { group, subject, kind, room, Field("Преподаватель"), week, code }.Any(value => value.Length > 150))
            throw Error("названия и код общей пары должны помещаться в 150 символов.");
        return new(row, code, group, Number("Подгруппа", 100), new(date.Value, start.Value, end.Value, subject, kind,
            Field("Преподаватель"), room, week.Length == 0 ? null : week, Number("Номер пары", 99), replacement));
    }
}
