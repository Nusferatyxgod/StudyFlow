using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

record SourceGroup(int Id, string Name, int Kurs, string Facul, string YearName, int FacultyId, string? ExternalId = null);
record SourceRow(int SourceGroupId, string SourceGroupName, long SourceLessonId, int SourceIndex,
    string GroupLabel, string Date, string StartsAt, string EndsAt, string SubjectLabel,
    int? TeacherId, string TeacherLabel, string RoomLabel, int WeekTypeId, string? WeekTypeName,
    int SubgroupNumber, int? SubgroupFromLabel, int EffectiveSubgroupNumber, int LessonNumber,
    bool IsReplacement, long[] SourceRowIds, JsonElement Raw);
record SourceFile(JsonElement Metadata, SourceGroup[] Groups, SourceRow[] Lessons);
record Participant(int? SourceGroupId, string Name, int Subgroup);
record ImportedLesson(int Id, string Date, string StartsAt, string EndsAt, string SubjectLabel,
    string Subject, string Kind, int? SourceTeacherId, string Teacher, string Room,
    int WeekTypeId, string? WeekTypeName, int LessonNumber, bool IsReplacement,
    Participant[] Participants, int[] SourceIndices, long[] SourceRowIds,
    string? ExternalTeacherKey = null, string? ExternalRoomKey = null, string? ExternalSubjectKey = null, JsonElement? Source = null, bool StreamConfirmed = false,
    int? AssignedTeacherId = null, int? AssignedRoomId = null);
record ImportMapping(string Key, string Kind, string Label, int? CatalogId, string Status, int[] Candidates);
record StreamCandidate(string Key, int[] LessonIds, string Date, string Subject, string[] Groups);
record ImportIssue(string Code, string Message, int[] LessonIds);
record ImportDocument(JsonElement Metadata, SourceGroup[] Groups, ImportedLesson[] Lessons,
    ImportMapping[] Mappings, string[] Warnings, AvailabilityBlock[]? Availability = null, ImportMapping[]? SourceMappings = null, ImportedLesson[]? RemovedLessons = null, string[]? ValidationWarnings = null);
record ImportReport(int SourceRows, int Lessons, int Groups, int EmptyGroups, int SubgroupRows,
    int Replacements, int Unmapped, int Ambiguous, int ConflictCount, bool IssuesTruncated,
    ImportMapping[] Mappings, StreamCandidate[] StreamCandidates, ImportIssue[] Issues, string[] Warnings, Dictionary<string, int> IssueCounts, bool ConflictScanIncomplete);

static partial class DgtuImport
{
    internal const string ExcelSourceFormat = "excel-schedule";
    internal static bool IsExcel(ImportDocument document) =>
        document.Metadata.TryGetProperty("sourceFormat", out var format) && format.GetString() == ExcelSourceFormat;

    public const int MaxArchiveBytes = 128 * 1024 * 1024;
    private const long MaxExpandedBytes = 512L * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    [GeneratedRegex(@"^(лек|лаб|пр|зач|экз|зчО|зч)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex KindPrefix();
    internal static string? KindFromLabel(string label) => KindPrefix().Match(label) is { Success: true } match ? match.Groups[1].Value : null;
    [GeneratedRegex(@"\bп\s*/\s*г\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SubgroupLabel();

    public static ImportDocument Parse(byte[] bytes, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream(bytes, false);
        using var zip = new ZipArchive(buffer, ZipArchiveMode.Read);
        if (zip.Entries.Count is < 4 or > 2000 || zip.Entries.Sum(x => x.Length) > MaxExpandedBytes)
            throw new InvalidDataException("Архив слишком большой: максимум 2000 файлов и 512 МиБ после распаковки.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName;
            if (name.EndsWith('/')) continue;
            if (name.StartsWith('/') || name.Contains('\\') || name.Split('/').Any(x => x is ".." or "." or "") || !entries.TryAdd(name, entry))
                throw new InvalidDataException("Некорректный или повторяющийся путь в ZIP. Файлы должны лежать в корне архива.");
        }
        ZipArchiveEntry Entry(string name) => entries.TryGetValue(name, out var entry) ? entry : throw new InvalidDataException($"В архиве отсутствует {name}.");
        var checkedNames = new HashSet<string>(StringComparer.Ordinal);
        using (var stream = Entry("SHA256SUMS.txt").Open())
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            while (reader.ReadLine() is { } line)
            {
                ct.ThrowIfCancellationRequested();
                var split = line.IndexOf("  ", StringComparison.Ordinal);
                if (split != 64 || !checkedNames.Add(line[(split + 2)..])) throw new InvalidDataException("Некорректный список SHA-256.");
                var name = line[(split + 2)..];
                using var content = Entry(name).Open();
                var hash = Convert.ToHexString(SHA256.HashData(content));
                if (!hash.Equals(line[..split], StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Не совпадает SHA-256 файла {name}.");
            }
        }
        if (entries.Keys.Any(x => x != "SHA256SUMS.txt" && !checkedNames.Contains(x)))
            throw new InvalidDataException("Каждый файл ZIP должен присутствовать в SHA256SUMS.txt.");
        T Read<T>(string name)
        {
            if (Entry(name).Length > 128L * 1024 * 1024) throw new InvalidDataException($"Слишком большой файл {name}.");
            using var stream = Entry(name).Open();
            return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException($"Пустой файл {name}.");
        }
        var manifest = Read<JsonElement>("manifest.json");
        var file = Read<SourceFile>("normalized-schedule.json");
        if (manifest.GetProperty("schemaVersion").GetInt32() != 1 || file.Metadata.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("Поддерживается схема архива ДГТУ версии 1.");
        var year = manifest.GetProperty("academicYear").GetString();
        if (string.IsNullOrWhiteSpace(year) || file.Metadata.GetProperty("academicYear").GetString() != year ||
            file.Groups is null || file.Lessons is null || file.Groups.Length > 5000 || file.Lessons.Length > 100000 ||
            file.Groups.Any(x => x is null) ||
            manifest.GetProperty("rowCount").GetInt32() != file.Lessons.Length ||
            manifest.GetProperty("downloadedGroups").GetInt32() != file.Groups.Length ||
            file.Groups.Select(x => x.Id).Distinct().Count() != file.Groups.Length ||
            file.Groups.Any(x => x.Id <= 0 || string.IsNullOrWhiteSpace(x.Name) || x.YearName != year))
            throw new InvalidDataException("Не согласованы учебный год, группы или количество строк архива.");
        var groups = file.Groups.ToDictionary(x => x.Id);
        var lessons = new List<ImportedLesson>();
        var warnings = new HashSet<string>(StringComparer.Ordinal)
        {
            "Снимок не является полным учебным годом и получен не одной транзакцией источника.",
            "Численность групп, вместимость и оборудование аудиторий неизвестны из архива. Справочники не создаются автоматически.",
            "Тип недели сохранён из источника; чётность ISO-недели не применяется. Конфликты проверяются по конкретным датам.",
            "Импортированный черновик не участвует в публикации общего ручного черновика."
        };
        var linkedCodes = new Dictionary<long, int>();
        for (var index = 0; index < file.Lessons.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = file.Lessons[index];
            if (row is null) throw new InvalidDataException($"Пустая исходная строка №{index + 1}.");
            if (!groups.TryGetValue(row.SourceGroupId, out var group) || row.SourceGroupName != group.Name ||
                row.Raw.ValueKind != JsonValueKind.Object || row.Raw.GetProperty("учебныйГод").GetString() != year ||
                row.SourceLessonId <= 0 || row.SourceRowIds is null || row.SourceRowIds.Length is < 1 or > 100 ||
                row.SourceRowIds.Any(x => x <= 0) || row.SubjectLabel is null ||
                row.Date is null || row.StartsAt is null || row.EndsAt is null || row.GroupLabel is null ||
                row.TeacherLabel is null || row.RoomLabel is null || row.SubgroupNumber < 0 || row.EffectiveSubgroupNumber < 0)
                throw new InvalidDataException($"Некорректная исходная строка №{index + 1}.");
            var kind = KindPrefix().Match(row.SubjectLabel);
            var subject = SubgroupLabel().Replace(KindPrefix().Replace(row.SubjectLabel, ""), "").Trim();
            if (subject.Length == 0) subject = row.SubjectLabel;
            var participants = new List<Participant> { new(group.Id, group.Name, row.EffectiveSubgroupNumber) };
            foreach (var label in row.GroupLabel.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct())
            {
                if (label == group.Name) continue;
                var found = file.Groups.Where(x => x.Name == label).ToArray();
                participants.Add(new(found.Length == 1 ? found[0].Id : null, label, row.EffectiveSubgroupNumber));
            }
            var lesson = new ImportedLesson(index + 1, row.Date, row.StartsAt, row.EndsAt, row.SubjectLabel,
                subject, kind.Success ? kind.Groups[1].Value.ToLowerInvariant() : "Не определён",
                row.TeacherId, row.TeacherLabel, row.RoomLabel, row.WeekTypeId, row.WeekTypeName,
                row.LessonNumber, row.IsReplacement, participants.Distinct().ToArray(), [index], row.SourceRowIds.Distinct().Order().ToArray());
            // Объединение по явным кодам источника; совпадения названий недостаточно.
            var related = lesson.SourceRowIds.Where(linkedCodes.ContainsKey).Select(x => linkedCodes[x]).Distinct().Order().ToArray();
            if (related.Length > 0 && related.All(i => Signature(lessons[i]) == Signature(lesson)))
            {
                var target = related[0];
                var combined = Combine(related.Select(i => lessons[i]).Append(lesson).ToArray());
                lessons[target] = combined;
                foreach (var old in related.Skip(1)) lessons[old] = lessons[old] with { SourceIndices = [] };
                foreach (var code in combined.SourceRowIds) linkedCodes[code] = target;
            }
            else
            {
                if (related.Length > 0) warnings.Add("Одинаковые исходные коды с различными данными оставлены отдельно: требуется проверка.");
                var target = lessons.Count;
                lessons.Add(lesson);
                foreach (var code in lesson.SourceRowIds) linkedCodes.TryAdd(code, target);
            }
        }
        return new(file.Metadata, file.Groups, lessons.Where(x => x.SourceIndices.Length > 0).ToArray(), [], warnings.ToArray());
    }

    private static string Signature(ImportedLesson l) => JsonSerializer.Serialize(new {
        l.Date, l.StartsAt, l.EndsAt, l.SubjectLabel, l.Subject, l.Kind, l.SourceTeacherId, l.Teacher, l.Room,
        l.WeekTypeId, l.WeekTypeName, l.LessonNumber, l.IsReplacement, l.ExternalTeacherKey, l.ExternalRoomKey, l.ExternalSubjectKey, l.AssignedTeacherId, l.AssignedRoomId
    }, Json);
    private static ImportedLesson Combine(ImportedLesson[] lessons) => lessons[0] with {
        Participants = lessons.SelectMany(x => x.Participants).Distinct().ToArray(),
        StreamConfirmed = true,
        SourceIndices = lessons.SelectMany(x => x.SourceIndices).Distinct().Order().ToArray(),
        SourceRowIds = lessons.SelectMany(x => x.SourceRowIds).Distinct().Order().ToArray()
    };
    public static StreamCandidate[] Candidates(ImportDocument document) => IsExcel(document) ? [] : document.Lessons
        .Where(l => !string.IsNullOrWhiteSpace(l.SubjectLabel))
        .GroupBy(Signature).Where(g => g.Count() > 1 && g.SelectMany(x => x.Participants).Select(x => x.Name).Distinct().Count() > 1)
        .Select(g => new StreamCandidate(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', g.Select(x => x.Id).Order())))),
            g.Select(x => x.Id).ToArray(), g.First().Date, g.First().Subject, g.SelectMany(x => x.Participants).Select(x => x.Name).Distinct().ToArray())).ToArray();
    public static ImportDocument Merge(ImportDocument document, string[] keys)
    {
        var candidates = Candidates(document).ToDictionary(x => x.Key);
        if (keys.Length > candidates.Count || keys.Distinct().Count() != keys.Length || keys.Any(x => x is null || !candidates.ContainsKey(x)))
            throw new InvalidDataException("Список подтверждённых общих пар устарел или некорректен.");
        var lessons = document.Lessons.ToDictionary(x => x.Id);
        foreach (var key in keys)
        {
            var ids = candidates[key].LessonIds;
            lessons[ids[0]] = Combine(ids.Select(id => lessons[id]).ToArray());
            foreach (var id in ids.Skip(1)) lessons.Remove(id);
        }
        return document with { Lessons = lessons.Values.OrderBy(x => x.Id).ToArray() };
    }

    public static string GroupKey(Participant p) => p.SourceGroupId is { } id ? $"groups:{id}" : $"groups:label:{p.Name}";
    public static string TeacherKey(ImportedLesson l) => l.AssignedTeacherId is { } assigned ? $"teachers:catalog:{assigned}" : l.ExternalTeacherKey is { } key ? $"teachers:source:{key}" : $"teachers:{l.SourceTeacherId?.ToString() ?? "null"}:{l.Teacher}";
    public static string SubjectKey(ImportedLesson l) => l.ExternalSubjectKey is { } key ? $"subjects:source:{key}" : $"subjects:{l.Subject}";
    public static string RoomKey(ImportedLesson l) => l.AssignedRoomId is { } assigned ? $"rooms:catalog:{assigned}" : l.ExternalRoomKey is { } key ? $"rooms:source:{key}" : $"rooms:{l.Room}";
    public static ImportMapping[] Map(ImportDocument document, Dictionary<string, CatalogItem[]> catalog)
    {
        var labels = new Dictionary<string, (string Kind, string Label)>();
        foreach (var mapping in document.SourceMappings ?? []) labels[mapping.Key] = (mapping.Kind, mapping.Label);
        foreach (var group in document.Groups) labels[$"groups:{group.Id}"] = ("groups", group.Name);
        foreach (var lesson in document.Lessons)
        {
            foreach (var p in lesson.Participants) labels[GroupKey(p)] = ("groups", p.Name);
            labels[TeacherKey(lesson)] = ("teachers", lesson.Teacher);
            labels[SubjectKey(lesson)] = ("subjects", lesson.Subject);
            labels[RoomKey(lesson)] = ("rooms", lesson.Room);
        }
        var saved = document.Mappings.ToDictionary(x => x.Key);
        return labels.OrderBy(x => x.Value.Kind).ThenBy(x => x.Value.Label).Select(pair =>
        {
            var (kind, label) = pair.Value;
            if (pair.Key.StartsWith(kind + ":catalog:", StringComparison.Ordinal))
            {
                var id = int.Parse(pair.Key[(kind.Length + 9)..]);
                return new ImportMapping(pair.Key, kind, label, id, catalog[kind].Any(x => x.Id == id) ? "manual" : "missing", [id]);
            }
            var externalId = kind == "groups" ? document.Groups.FirstOrDefault(g => pair.Key == $"groups:{g.Id}")?.ExternalId
                : pair.Key.StartsWith(kind + ":source:", StringComparison.Ordinal) ? pair.Key[(kind.Length + 8)..] : null;
            var candidates = externalId is null ? [] : catalog[kind].Where(x => x.SourceIds?.Contains(externalId) == true).Select(x => x.Id).ToArray();
            if (candidates.Length == 0) candidates = catalog[kind].Where(x => x.Name.Trim() == label.Trim() && label.Trim().Length > 0).Select(x => x.Id).ToArray();
            if (saved.TryGetValue(pair.Key, out var previous) && previous.Status is "manual" or "missing")
                return previous with { Status = previous.CatalogId is null || catalog[kind].Any(x => x.Id == previous.CatalogId) ? "manual" : "missing", Candidates = candidates };
            return new ImportMapping(pair.Key, kind, label, candidates.Length == 1 ? candidates[0] : null,
                candidates.Length == 1 ? "matched" : candidates.Length == 0 ? "unmapped" : "ambiguous", candidates);
        }).ToArray();
    }

    public static bool ValidTime(ImportedLesson l) => DateOnly.TryParseExact(l.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
        && date.Year is >= 2000 and <= 2100
        && TimeOnly.TryParseExact(l.StartsAt, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
        && TimeOnly.TryParseExact(l.EndsAt, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) && start < end;
    public static ImportReport Report(ImportDocument document, Dictionary<string, CatalogItem[]> catalog)
    {
        var excel = IsExcel(document);
        var mappings = Map(document, catalog);
        var lookup = mappings.ToDictionary(x => x.Key);
        var issues = new List<ImportIssue>();
        var conflictCount = 0;
        var truncated = false;
        var issueCounts = new Dictionary<string, int>();
        void Issue(string code, string message, params int[] ids)
        {
            issueCounts[code] = issueCounts.GetValueOrDefault(code) + 1;
            if (issues.Count < 5000 && issueCounts[code] <= 200) issues.Add(new(code, message, ids)); else truncated = true;
        }
        foreach (var l in document.Lessons)
        {
            if (DraftScheduler.Unavailable(l, document, lookup)) Issue("availability", "Занятие пересекается с заданной недоступностью преподавателя или аудитории.", l.Id);
            if (string.IsNullOrWhiteSpace(l.SubjectLabel)) Issue("subject", "Источник не указал дисциплину; строка сохранена для уточнения.", l.Id);
            if (!ValidTime(l)) Issue("time", "Некорректные дата или время; исходная запись сохранена.", l.Id);
            if (l.WeekTypeName is null && !excel) Issue("week", $"Неизвестный тип недели источника: {l.WeekTypeId}.", l.Id);
            if (l.Kind == "Не определён") Issue("kind", "Вид занятия требует уточнения.", l.Id);
            if (l.Source is { } sourceKind && sourceKind.GetProperty("lessonType").GetProperty("code").ValueKind == JsonValueKind.Null && l.Kind != "Не определён")
                Issue("kind", "Вид занятия источника не нормализован; подпись сохранена для уточнения.", l.Id);
            if (l.Source is { } original && original.TryGetProperty("teacherIds", out var teachers) && teachers.ValueKind == JsonValueKind.Array && teachers.GetArrayLength() > 1)
                Issue("teachers", "Источник содержит нескольких преподавателей. Все исходные ID сохранены; перед расчётом требуется уточнение назначения.", l.Id);
            if (l.Teacher.Contains(',')) Issue("teachers", "В строке перечислено несколько преподавателей: одно сопоставление не описывает их всех.", l.Id);
            if (l.Participants.Any(x => x.SourceGroupId is null)) Issue("participants", "В названии есть группа вне однозначного каталога архива.", l.Id);
            int? Bound(string key) => lookup[key].Status == "missing" ? null : lookup[key].CatalogId;
            var teacher = Bound(TeacherKey(l));
            var subject = Bound(SubjectKey(l));
            if (teacher is not null && subject is not null && !catalog["teachers"].Single(x => x.Id == teacher).SubjectIds.Contains(subject.Value))
                Issue("qualification", "В Catalog не подтверждена связь преподавателя с дисциплиной.", l.Id);
            var roomId = Bound(RoomKey(l));
            var groupIds = l.Participants.Select(p => Bound(GroupKey(p))).Distinct().ToArray();
            if (roomId is { } room && groupIds.All(x => x is not null))
            {
                var students = groupIds.Select(id => catalog["groups"].Single(x => x.Id == id).StudentCount).ToArray();
                var capacity = catalog["rooms"].Single(x => x.Id == room).Capacity;
                if (capacity is not null && students.All(x => x is not null) && students.Sum(x => x!.Value) > capacity)
                    Issue("capacity", "Вместимость меньше суммарной численности сопоставленных групп. Для подгрупп использована полная численность: их размеры неизвестны.", l.Id);
            }
        }
        // По датам и ресурсам: различные подгруппы не конфликтуют по группе.
        // Неизвестные/нулевые идентификаторы преподавателей не считаются одним человеком.
        var pairs = new HashSet<(int, int)>();
        var signatures = document.Lessons.ToDictionary(x => x.Id, Signature);
        var comparisons = 0;
        var scanIncomplete = false;
        var buckets = new Dictionary<string, List<ImportedLesson>>();
        foreach (var l in document.Lessons.Where(ValidTime))
        {
            var teacherMapping = lookup[TeacherKey(l)].CatalogId;
            var roomMapping = lookup[RoomKey(l)].CatalogId;
            var resources = l.Participants.Select(p => $"g:{lookup[GroupKey(p)].CatalogId?.ToString() ?? GroupKey(p)}").ToList();
            if (teacherMapping is not null || l.ExternalTeacherKey is not null || l.SourceTeacherId > 0) resources.Add($"t:{(teacherMapping is not null ? $"catalog:{teacherMapping}" : l.ExternalTeacherKey is not null ? TeacherKey(l) : $"source:{l.SourceTeacherId}")}");
            if (!string.IsNullOrWhiteSpace(l.Room)) resources.Add($"r:{roomMapping?.ToString() ?? (l.ExternalRoomKey is not null ? RoomKey(l) : l.Room)}");
            foreach (var resource in resources.Distinct())
            {
                var key = l.Date + ":" + resource;
                if (!buckets.TryGetValue(key, out var bucket)) buckets[key] = bucket = [];
                bucket.Add(l);
            }
        }
        foreach (var (key, bucket) in buckets)
        {
            if (scanIncomplete) break;
            var sorted = bucket.OrderBy(x => x.StartsAt, StringComparer.Ordinal).ToArray();
            for (var i = 0; i < sorted.Length && !scanIncomplete; i++)
            for (var j = i + 1; j < sorted.Length && string.CompareOrdinal(sorted[j].StartsAt, sorted[i].EndsAt) < 0; j++)
            {
                if (++comparisons > 1_000_000) { scanIncomplete = true; break; }
                var a = sorted[i]; var b = sorted[j];
                if (key.Contains(":g:", StringComparison.Ordinal) && !a.Participants.Any(p => b.Participants.Any(q =>
                    (GroupKey(p) == GroupKey(q) || lookup[GroupKey(p)].CatalogId is { } id && id == lookup[GroupKey(q)].CatalogId)
                    && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup)))) continue;
                var pair = (Math.Min(a.Id, b.Id), Math.Max(a.Id, b.Id));
                if (!pairs.Add(pair)) continue;
                conflictCount++;
                Issue(signatures[a.Id] == signatures[b.Id] ? "possibleStream" : "conflict",
                    excel ? "Пересечение ресурсов. Проверьте строки Excel и код общей пары." :
                    "Пересечение ресурсов. Совпадающие пары разных групп требуют подтверждения общего занятия; автоматически не объединяются.", pair.Item1, pair.Item2);
            }
        }
        return new(document.Lessons.Concat(document.RemovedLessons ?? []).Sum(x => x.SourceIndices.Length), document.Lessons.Length, document.Groups.Length,
            document.Groups.Count(g => !document.Lessons.Any(l => l.Participants.Any(p => p.SourceGroupId == g.Id))),
            excel ? document.Lessons.Sum(lesson => lesson.Source?.GetProperty("rows").EnumerateArray().Count(row => row.GetProperty("subgroup").GetInt32() > 0) ?? 0)
                : document.Lessons.Where(x => x.Participants.Any(p => p.Subgroup > 0)).Sum(x => x.SourceIndices.Length),
            document.Lessons.Where(x => x.IsReplacement).Sum(x => x.SourceIndices.Length),
            mappings.Count(x => x.CatalogId is null || x.Status == "missing"), mappings.Count(x => x.Status == "ambiguous"),
            conflictCount, truncated, mappings, Candidates(document), issues.ToArray(), document.Warnings, issueCounts, scanIncomplete);
    }
}
