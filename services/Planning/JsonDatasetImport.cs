using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

// JSON 0.1 — отдельный контракт. Исходные файлы сохраняются, Catalog не изменяется.
static class JsonDatasetImport
{
    public static void ValidatePath(string path)
    {
        if (path.Length is < 1 or > 300 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/') ||
            path.Split('/').Any(x => x is "" or "." or "..")) throw new InvalidDataException($"Недопустимый путь файла: {path}.");
    }
    public static byte[] Pack(Dictionary<string, byte[]> files)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
            foreach (var pair in files.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var entry = zip.CreateEntry(pair.Key, CompressionLevel.Fastest);
                entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var content = entry.Open(); content.Write(pair.Value);
            }
        return output.ToArray();
    }
    private static string? Text(JsonElement item, string field)
    {
        var value = item.GetProperty(field);
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"Поле {field} должно быть строкой или null.");
        var text = value.GetString()!;
        if (text.Length > 2000) throw new InvalidDataException($"Слишком длинное поле {field}.");
        return text;
    }
    private static string Required(JsonElement item, string field) => Text(item, field) is { Length: > 0 } text ? text : throw new InvalidDataException($"Не заполнено {field}.");
    private static JsonElement[] Array(JsonElement item, string field)
    {
        var value = item.GetProperty(field);
        if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Поле {field} должно быть массивом.");
        return value.EnumerateArray().ToArray();
    }
    private static int Number(JsonElement item, string field)
    {
        var value = item.GetProperty(field);
        if (value.ValueKind == JsonValueKind.Null) return 0;
        if (!value.TryGetInt32(out var number) || number < 0) throw new InvalidDataException($"Поле {field} должно быть неотрицательным целым или null.");
        return number;
    }
    private static void UniqueProperties(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException($"Повтор JSON поля {property.Name}.");
                UniqueProperties(property.Value);
            }
        }
        else if (item.ValueKind == JsonValueKind.Array) foreach (var child in item.EnumerateArray()) UniqueProperties(child);
    }
    public static ImportDocument Parse(Dictionary<string, byte[]> files, CancellationToken ct = default)
    {
        if (files.Count is < 1 or > 2000 || files.Values.Sum(x => (long)x.Length) > DgtuImport.MaxArchiveBytes)
            throw new InvalidDataException("Набор превышает ограничение 128 МиБ или 2000 файлов.");
        foreach (var name in files.Keys) ValidatePath(name);
        JsonElement Read(string name)
        {
            ct.ThrowIfCancellationRequested();
            if (!files.TryGetValue(name, out var bytes)) throw new InvalidDataException($"Отсутствует {name}. Выберите папку снимка вместе с raw.");
            using var json = JsonDocument.Parse(bytes);
            // В raw сохраняется весь ответ; нормализованные документы не допускают неоднозначных ключей.
            if (!name.StartsWith("raw/", StringComparison.Ordinal)) UniqueProperties(json.RootElement);
            return json.RootElement.Clone();
        }
        var manifest = Read("manifest.json");
        if (Required(manifest, "schemaVersion") != "0.1") throw new InvalidDataException("Поддерживается формат JSON 0.1.");
        var dataset = Required(manifest, "datasetId");
        var year = Required(manifest, "academicYear");
        if (Required(manifest, "timezone") != "Europe/Moscow") throw new InvalidDataException("В этой версии поддерживается Europe/Moscow.");
        var listed = new HashSet<string>(StringComparer.Ordinal) { "manifest.json" };
        foreach (var file in Array(manifest, "files"))
        {
            ct.ThrowIfCancellationRequested();
            var path = Required(file, "path"); ValidatePath(path);
            if (!listed.Add(path) || !files.TryGetValue(path, out var bytes)) throw new InvalidDataException($"Отсутствующий или повторный файл манифеста: {path}.");
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(Required(file, "sha256"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Не совпадает SHA-256 файла {path}.");
            if (file.GetProperty("itemCount").ValueKind != JsonValueKind.Null && Array(Read(path), "items").Length != Number(file, "itemCount"))
                throw new InvalidDataException($"Не совпадает количество записей {path}.");
        }
        if (files.Keys.Any(x => !listed.Contains(x))) throw new InvalidDataException("Все загруженные файлы должны быть перечислены в manifest.json.");
        JsonElement[] Items(string kind)
        {
            var root = Read(kind + ".json");
            if (Required(root, "schemaVersion") != "0.1" || Required(root, "datasetId") != dataset || Required(root, "entityType") != kind)
                throw new InvalidDataException($"Не согласованы версия, datasetId или entityType в {kind}.json.");
            var items = Array(root, "items");
            if (items.Length > 100000 || items.Select(x => Required(x, "id")).Distinct().Count() != items.Length)
                throw new InvalidDataException($"Повторные ID или слишком много записей в {kind}.json.");
            return items;
        }
        var sources = Items("sources").ToDictionary(x => Required(x, "id"));
        var raw = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var src in sources.Values)
        {
            var path = Required(src, "rawFile"); ValidatePath(path);
            if (!path.StartsWith("raw/", StringComparison.Ordinal) || !files.TryGetValue(path, out var body) ||
                !Convert.ToHexString(SHA256.HashData(body)).Equals(Required(src, "sha256"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Не согласован исходный ответ {path}.");
        }
        void References(JsonElement item)
        {
            var refs = Array(item, "sourceRefs");
            if (refs.Length == 0) throw new InvalidDataException("У записи отсутствует происхождение sourceRefs.");
            foreach (var reference in refs)
            {
                if (!sources.TryGetValue(Required(reference, "sourceId"), out var src)) throw new InvalidDataException("Не существует sourceId.");
                var pointer = Text(reference, "pointer") ?? throw new InvalidDataException("JSON Pointer не может быть null.");
                if (pointer == "") continue;
                var path = Required(src, "rawFile");
                if (!raw.TryGetValue(path, out var value)) raw[path] = value = Read(path);
                try
                {
                    if (!pointer.StartsWith('/')) throw new InvalidDataException("Неверный JSON Pointer.");
                    foreach (var segment in pointer[1..].Split('/'))
                    {
                        var part = segment.Replace("~1", "/").Replace("~0", "~");
                        if (value.ValueKind == JsonValueKind.Array)
                        {
                            if (!int.TryParse(part, out var index) || index < 0 || index >= value.GetArrayLength()) throw new InvalidDataException("Неверный индекс JSON Pointer.");
                            value = value[index];
                        }
                        else value = value.GetProperty(part);
                    }
                }
                catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
                { throw new InvalidDataException($"Не разрешается JSON Pointer {pointer} в {path}."); }
            }
        }
        var kinds = new[] { "faculties", "groups", "teachers", "subjects", "rooms", "calendar", "buildings", "equipment", "teaching-load", "availability" };
        var tables = new Dictionary<string, Dictionary<string, JsonElement>>();
        foreach (var kind in kinds)
        {
            var optional = kind is "calendar" or "buildings" or "equipment" or "teaching-load" or "availability";
            var rows = optional && !files.ContainsKey(kind + ".json") ? [] : Items(kind);
            tables[kind] = rows.ToDictionary(x => Required(x, "id"));
            foreach (var row in rows) References(row);
        }
        var collection = Read("collection-report.json");
        if (Required(collection, "schemaVersion") != "0.1" || Required(collection, "datasetId") != dataset) throw new InvalidDataException("Не согласован отчёт сбора.");
        string? Link(JsonElement row, string field, string table)
        {
            var id = Text(row, field);
            if (id is not null && !tables[table].ContainsKey(id)) throw new InvalidDataException($"Не существует {table}: {id}.");
            return id;
        }
        var facultyNumbers = tables["faculties"].Keys.Order().Select((id, i) => (id, number: i + 1)).ToDictionary(x => x.id, x => x.number);
        var groupNumbers = tables["groups"].Keys.Order().Select((id, i) => (id, number: i + 1)).ToDictionary(x => x.id, x => x.number);
        if (groupNumbers.Count > 5000) throw new InvalidDataException("Допускается до 5000 групп.");
        var groups = tables["groups"].Select(pair => {
            var g = pair.Value; var faculty = Link(g, "facultyId", "faculties");
            if (Required(g, "academicYear") != year) throw new InvalidDataException("Учебный год группы не совпадает с манифестом.");
            return new SourceGroup(groupNumbers[pair.Key], Required(g, "name"), Number(g, "course"), faculty is null ? "" : Text(tables["faculties"][faculty], "shortName") ?? "", year, faculty is null ? 0 : facultyNumbers[faculty], pair.Key);
        }).ToArray();
        foreach (var group in tables["groups"].Values)
        {
            if (group.GetProperty("studentCount").ValueKind != JsonValueKind.Null && Number(group, "studentCount") == 0) throw new InvalidDataException("Численность должна быть положительной или null.");
            var subgroupIds = Array(group, "subgroups").Select(s => Required(s, "id")).ToArray();
            if (subgroupIds.Distinct().Count() != subgroupIds.Length) throw new InvalidDataException("Повтор ID подгруппы.");
        }
        foreach (var room in tables["rooms"].Values)
        {
            Link(room, "buildingId", "buildings");
            if (room.GetProperty("capacity").ValueKind != JsonValueKind.Null && Number(room, "capacity") == 0) throw new InvalidDataException("Вместимость должна быть положительной или null.");
            if (room.GetProperty("equipment").ValueKind != JsonValueKind.Null)
                foreach (var equipment in Array(room, "equipment")) Link(equipment, "equipmentId", "equipment");
        }
        var weeks = tables["calendar"].Values.SelectMany(c => Array(c, "weekTypes")).ToDictionary(x => Required(x, "id"));
        var weekNumbers = weeks.Keys.Order().Select((id, i) => (id, number: int.TryParse(Text(weeks[id], "sourceId"), out var n) ? n : -i - 1)).ToDictionary(x => x.id, x => x.number);
        var rowsOfLessons = Items("lessons");
        var warnings = new HashSet<string> {
            "JSON 0.1: исходные файлы сохранены без изменения байтов. ZIP для скачивания формируется сервером из выбранной папки.",
            "Импорт создаёт отдельный черновик; Catalog, ручной черновик и опубликованное расписание не изменяются.",
            "Неизвестные вместимость, численность и оборудование не выдумываются. Данные источника остаются в исходных файлах, проверки используют сопоставленный Catalog.",
            "Верхняя и нижняя недели не приравниваются к чётности ISO-недель. Проверяются конкретные даты.",
            "Нормативная нагрузка, календарные повторения и ограничения из дополнительных JSON сохранены для последующей адаптации, но пока не применяются расчётом."
        };
        var issues = Array(collection, "issues");
        if (!collection.GetProperty("completeForRequestedScope").GetBoolean()) warnings.Add("Источник отмечен как неполный: изучите отчёт сбора перед подтверждением.");
        if (issues.Length > 0) warnings.Add($"В отчёте сбора {issues.Length} замечаний; исходный отчёт доступен в сохранённом наборе.");
        var lessons = new List<ImportedLesson>();
        for (var index = 0; index < rowsOfLessons.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var row = rowsOfLessons[index]; References(row);
            if (Required(row, "timezone") != "Europe/Moscow") throw new InvalidDataException("Часовой пояс занятия не поддерживается.");
            var subject = Link(row, "subjectId", "subjects"); var room = Link(row, "roomId", "rooms");
            var teacherIds = row.GetProperty("teacherIds").ValueKind == JsonValueKind.Null ? [] : Array(row, "teacherIds").Select(x => x.GetString() ?? throw new InvalidDataException("Пустой ID преподавателя.")).ToArray();
            if (teacherIds.Any(id => !tables["teachers"].ContainsKey(id)) || teacherIds.Distinct().Count() != teacherIds.Length) throw new InvalidDataException("Неизвестные или повторные ID преподавателей.");
            var participants = Array(row, "participants").Select(p => {
                var group = Link(p, "groupId", "groups") ?? throw new InvalidDataException("Не указана группа участника.");
                var subgroup = Text(p, "subgroupId");
                if (subgroup is not null && !Array(tables["groups"][group], "subgroups").Any(s => Required(s, "id") == subgroup)) throw new InvalidDataException("Подгруппа не принадлежит указанной группе.");
                var effective = Text(p, "effectiveSubgroupNumber");
                if (effective is not null && (!int.TryParse(effective, out var number) || number <= 0)) throw new InvalidDataException("Редактор пока поддерживает только положительные номера подгрупп.");
                return new Participant(groupNumbers[group], Required(tables["groups"][group], "name"), effective is null ? 0 : int.Parse(effective));
            }).ToArray();
            if (participants.Length is < 1 or > 500) throw new InvalidDataException("Укажите 1–500 участников занятия.");
            if (participants.Distinct().Count() != participants.Length) throw new InvalidDataException("Повтор участников занятия.");
            var shared = Required(row.GetProperty("sharedLesson"), "status");
            if (shared is not ("unconfirmed" or "sourceConfirmed" or "none")) throw new InvalidDataException("Неизвестный статус общей пары.");
            if (participants.Select(p => p.SourceGroupId).Distinct().Count() > 1 && shared != "sourceConfirmed")
                warnings.Add("Есть исходные занятия нескольких групп без явного подтверждения общей пары. Перед расчётом требуется проверка состава участников.");
            var week = Text(row, "weekTypeId");
            if (week is not null && !weeks.ContainsKey(week)) throw new InvalidDataException("Не существует тип недели занятия.");
            var teacher = teacherIds.Length == 1 ? teacherIds[0] : null;
            int? teacherNumber = teacher is not null && int.TryParse(Text(tables["teachers"][teacher], "sourceId"), out var tid) && tid > 0 ? tid : null;
            var kind = row.GetProperty("lessonType");
            var code = Text(kind, "code");
            if (code is not (null or "lecture" or "practice" or "laboratory" or "consultation" or "exam" or "credit" or "graded_credit" or "other"))
                throw new InvalidDataException("Неизвестный нормализованный код вида занятия; используйте null и сохраните исходную подпись.");
            var replacement = Required(row.GetProperty("replacement"), "status");
            if (replacement is not ("unknown" or "none" or "replaced" or "cancelled")) throw new InvalidDataException("Неизвестный статус замены.");
            lessons.Add(new(index + 1, Text(row, "date") ?? "", Text(row, "startsAt") ?? "", Text(row, "endsAt") ?? "", Text(row, "subjectLabel") ?? "",
                subject is null ? "" : Required(tables["subjects"][subject], "name"), Text(kind, "label") ?? Text(kind, "code") ?? DgtuImport.KindFromLabel(Text(row, "subjectLabel") ?? "") ?? "Не определён", teacherNumber,
                string.Join(", ", teacherIds.Select(id => Required(tables["teachers"][id], "displayName"))), room is null ? "" : Required(tables["rooms"][room], "label"),
                week is null ? 0 : weekNumbers[week], week is null ? null : Text(weeks[week], "label"), Number(row, "pairNumber"),
                replacement == "replaced", participants, [index], [index + 1L], teacher, room, subject, row.Clone()));
        }
        var seeds = tables.Where(x => x.Key is "teachers" or "subjects" or "rooms").SelectMany(t => t.Value.Select(pair =>
            new ImportMapping($"{t.Key}:source:{pair.Key}", t.Key, Required(pair.Value, t.Key == "teachers" ? "displayName" : t.Key == "rooms" ? "label" : "name"), null, "unmapped", []))).ToArray();
        var dates = lessons.Select(x => x.Date).Where(x => x.Length > 0).Order().ToArray();
        var metadata = JsonSerializer.SerializeToElement(new { schemaVersion = "0.1", sourceFormat = "json-folder", datasetId = dataset, academicYear = year,
            dateRange = new { from = dates.FirstOrDefault(), to = dates.LastOrDefault() }, weekTypes = weeks.Values.ToArray(), referenceCounts = tables.ToDictionary(x => x.Key, x => x.Value.Count), collectionReport = collection });
        return new(metadata, groups, lessons.ToArray(), [], warnings.ToArray(), SourceMappings: seeds);
    }
}
