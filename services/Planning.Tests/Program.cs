using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static byte[] Archive(SourceRow[] rows, bool damaged = false, string? additionalPath = null)
{
    var groups = new[] { new SourceGroup(101, "ИС-21", 2, "Тест", "2026-2027", 1), new SourceGroup(102, "ИС-22", 2, "Тест", "2026-2027", 1), new SourceGroup(103, "Пустая", 1, "Тест", "2026-2027", 1) };
    var metadata = JsonSerializer.SerializeToElement(new { schemaVersion = 1, academicYear = "2026-2027", rowCount = rows.Length, downloadedGroups = groups.Length, dateRange = new { from = "2026-10-05", to = "2026-10-05" } });
    var files = new Dictionary<string, byte[]> {
        ["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(metadata),
        ["normalized-schedule.json"] = JsonSerializer.SerializeToUtf8Bytes(new SourceFile(metadata, groups, rows), DgtuImport.Json),
        ["raw/schedules/101.json"] = JsonSerializer.SerializeToUtf8Bytes(rows.Select(x => x.Raw)),
        ["sources.json"] = "[]"u8.ToArray()
    };
    if (additionalPath is not null) files.Add(additionalPath, "x"u8.ToArray());
    var checksums = string.Join('\n', files.Select(x => $"{Convert.ToHexString(SHA256.HashData(x.Value))}  {x.Key}"));
    if (damaged) files["sources.json"] = "{}"u8.ToArray();
    files["SHA256SUMS.txt"] = Encoding.UTF8.GetBytes(checksums);
    using var stream = new MemoryStream();
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        foreach (var (name, bytes) in files) { using var output = zip.CreateEntry(name).Open(); output.Write(bytes); }
    return stream.ToArray();
}
static SourceRow Row(int group, long code, long[] codes, int subgroup = 0, int teacher = 11, string room = "Аудитория 201") => new(
    group, group == 101 ? "ИС-21" : "ИС-22", code, 0, group == 101 ? "ИС-21" : "ИС-22", "2026-10-05", "09:00", "10:30",
    subgroup == 0 ? "лек Базы данных" : $"лаб Базы данных п/г {subgroup}", teacher, "Иванова А. В.", room,
    3, null, 0, subgroup > 0 ? subgroup : null, subgroup, 1, false, codes,
    JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["учебныйГод"] = "2026-2027", ["код"] = code, ["номерПодгруппы"] = 0 }));
if (args.Length == 2 && args[0] == "--validate-import-examples")
{
    ImportExampleChecks.Validate(args[1]);
    return;
}
if (args.Length == 2 && args[0] == "--validate-json-folder")
{
    var folder = Path.GetFullPath(args[1]);
    var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(x => Path.GetRelativePath(folder, x).Replace('\\', '/'), File.ReadAllBytes);
    var document = JsonDatasetImport.Parse(files);
    Console.WriteLine(JsonSerializer.Serialize(new { groups = document.Groups.Length, lessons = document.Lessons.Length, files = files.Count }, DgtuImport.Json));
    return;
}
static void Rejected(byte[] archive, string message)
{
    try { DgtuImport.Parse(archive); } catch (InvalidDataException) { return; }
    throw new Exception(message);
}
PublishedLessonSlotChecks.Run();
var data = new Dictionary<string, CatalogItem[]> {
    ["groups"] = [new(1, "ИС-21", null, 20, [], []), new(2, "ИС-22", null, 18, [], [])],
    ["teachers"] = [new(1, "Иванова А. В.", null, null, [], [1])],
    ["subjects"] = [new(1, "Базы данных", null, null, [], [])],
    ["rooms"] = [new(1, "Аудитория 201", 60, null, [], [])], ["equipment"] = []
};
foreach (var kind in new[] { "зч", "зчО" }) {
    var parsed = DgtuImport.Parse(Archive([Row(101, 1, [1]) with { SubjectLabel = kind + " Базы данных" }]));
    Check(parsed.Lessons[0].Kind == kind.ToLowerInvariant() && parsed.Lessons[0].Subject == "Базы данных", "Зачёт и зачёт с оценкой должны распознаваться отдельно.");
}
var explicitStream = DgtuImport.Parse(Archive([Row(101, 1, [1, 2]), Row(102, 2, [1, 2])]));
Check(explicitStream.Lessons.Length == 1 && explicitStream.Lessons[0].Participants.Length == 2, "Явные общие коды должны объединяться.");
Check(explicitStream.Lessons[0].SourceIndices.Length == 2 && explicitStream.Lessons[0].SourceRowIds.SequenceEqual([1L, 2L]), "Происхождение строк потеряно.");
Check(DgtuImport.Report(explicitStream, data).ConflictCount == 0, "Общая пара не должна конфликтовать сама с собой.");
var separate = DgtuImport.Parse(Archive([Row(101, 1, [1]), Row(102, 2, [2])]));
Check(separate.Lessons.Length == 2 && DgtuImport.Candidates(separate).Length == 1, "Разные коды не должны автоматически объединяться.");
var merged = DgtuImport.Merge(separate, [DgtuImport.Candidates(separate)[0].Key]);
PublicationChecks.Run(merged);
Check(merged.Lessons.Length == 1 && merged.Lessons[0].Participants.Length == 2, "Подтверждённый поток не объединён.");
var subgroup = DgtuImport.Parse(Archive([Row(101, 1, [1], 1, 11, "А"), Row(101, 2, [2], 2, 12, "Б")]));
Check(subgroup.Lessons[0].Subject == "Базы данных" && subgroup.Lessons[0].Kind == "лаб", "Дисциплина и вид занятия не разобраны.");
Check(subgroup.Lessons[0].Participants[0].Subgroup == 1 && subgroup.Lessons[0].WeekTypeId == 3 && subgroup.Lessons[0].WeekTypeName is null, "Подгруппа или неизвестная неделя потеряны.");
var emptyCatalog = data.ToDictionary(x => x.Key, _ => Array.Empty<CatalogItem>());
Check(DgtuImport.Report(subgroup, emptyCatalog).ConflictCount == 0, "Разные подгруппы и разные ресурсы не конфликтуют.");
var whole = subgroup with { Lessons = subgroup.Lessons.Append(subgroup.Lessons[0] with { Id = 3, SourceTeacherId = 13, Teacher = "Другой", Room = "В", Participants = [new(101, "ИС-21", 0)] }).ToArray() };
Check(DgtuImport.Report(whole, emptyCatalog).ConflictCount == 2, "Вся группа должна пересекаться с обеими подгруппами.");
var unknownTeachers = subgroup with { Lessons = subgroup.Lessons.Select(l => l with { SourceTeacherId = 0, Teacher = "" }).ToArray() };
Check(DgtuImport.Report(unknownTeachers, emptyCatalog).ConflictCount == 0, "Нулевой код не означает одного преподавателя.");
var duplicatedTeacher = data.ToDictionary(x => x.Key, x => x.Value);
duplicatedTeacher["teachers"] = [.. data["teachers"], new(2, "Иванова А. В.", null, null, [], [])];
Check(DgtuImport.Report(separate, duplicatedTeacher).Ambiguous == 1, "Однофамильцев нельзя сопоставлять автоматически.");
Rejected(Archive([Row(101, 1, [1])], damaged: true), "Повреждённый архив принят.");
Rejected(Archive([Row(101, 1, [1])], additionalPath: "../outside"), "Обход пути принят.");
Rejected(Archive([Row(101, 1, [1]) with { SourceGroupName = "Чужая" }]), "Несогласованные группы приняты.");
var emptySubject = DgtuImport.Parse(Archive([Row(101, 1, [1]) with { TeacherId = null, TeacherLabel = "", RoomLabel = "", SubjectLabel = "" }]));
Check(emptySubject.Lessons.Length == 1 && emptySubject.Lessons[0].SourceTeacherId is null, "Пустые поля источника потеряны.");
var workload = DraftScheduler.Workload(merged);
Check(workload.Teachers.Single().Minutes == 90 && workload.Groups.Length == 2 && workload.Groups.All(x => x.Minutes == 90), "Поток неверно учтён в объёме занятий.");
TimeSlot[] slots = [new("09:00", "10:30"), new("11:00", "12:30")];
var calculation = DraftScheduler.Calculate(merged, 1, slots, data);
Check(calculation.Placed.Length == 1 && calculation.Unplaced.Length == 0 && calculation.Placed[0].Participants.Length == 2, "Подтверждённый поток не размещён.");
var blocked = merged with { Availability = [new(Guid.NewGuid(), DgtuImport.TeacherKey(merged.Lessons[0]), "2026-10-05", "09:00", "10:30", "Недоступен")] };
DraftScheduler.ValidateAvailability(blocked.Availability, DgtuImport.Map(blocked, data));
var moved = DraftScheduler.Calculate(blocked, 1, slots, data);
Check(moved.Placed.Single().StartsAt == "11:00" && moved.Placed[0].Date == merged.Lessons[0].Date, "Ограничение доступности или исходная дата нарушены.");
Check(DgtuImport.Report(blocked, data).IssueCounts["availability"] == 1, "Недоступность не показана в отчёте.");
Check(DraftScheduler.Calculate(separate, 1, slots, data).Unplaced.Length == 2, "Неуточнённые потоки нельзя рассчитывать молча.");
Check(DraftScheduler.Calculate(merged, 1, slots, emptyCatalog).Unplaced.Length == 1, "Расчёт выдумал справочники.");
var smallRoom = data.ToDictionary(x => x.Key, x => x.Value);
smallRoom["rooms"] = [data["rooms"][0] with { Capacity = 30 }];
Check(DraftScheduler.Calculate(merged, 1, slots, smallRoom).Unplaced.Single().Reason.Contains("мест"), "Не проверена суммарная вместимость потока.");
Check(DraftScheduler.Calculate(blocked, 1, [slots[0]], data).Unplaced.Length == 1, "Неразмещённое занятие потеряно.");
var laterSubject = merged with { Lessons = [merged.Lessons[0], merged.Lessons[0] with { Id = 5, SubjectLabel = "пр Базы данных", Kind = "пр", Participants = [new(101, "ИС-21", 1)] }] };
var staggered = DraftScheduler.Calculate(laterSubject, 1, slots, data);
Check(staggered.Placed.Length == 2 && staggered.Placed.Select(x => x.StartsAt).Distinct().Count() == 2, "Расчёт не устранил конфликт преподавателя/аудитории.");
var changed = merged with { Mappings = [new(DgtuImport.RoomKey(merged.Lessons[0]), "rooms", "Аудитория 201", null, "manual", [])] };
Check(DgtuImport.Map(changed, data).Single(x => x.Kind == "rooms").CatalogId is null, "Ручное снятие сопоставления потеряно.");
var dense = merged with { Lessons = Enumerable.Range(1, 1500).Select(id => merged.Lessons[0] with { Id = id, SourceTeacherId = null, Teacher = "", Room = "", Participants = [new(101, "ИС-21", 0)] }).ToArray() };
Check(DgtuImport.Report(dense, emptyCatalog).ConflictScanIncomplete, "Чрезмерный набор пересечений должен явно ограничивать проверку.");
if (args.Length == 2 && args[0] == "--fixture")
{
    SourceRow[] fixture = [Row(101, 1, [1]), Row(102, 2, [2]), Row(101, 3, [3], 1) with { Date = "2026-10-06", IsReplacement = true }];
    File.WriteAllBytes(args[1], Archive(fixture));
    File.WriteAllBytes(args[1] + ".browser.zip", Archive(fixture, additionalPath: "browser.txt"));
    foreach(var suffix in new[] { ".json-draft-api", ".json-draft-browser" })
    foreach(var (path,bytes) in JsonImportChecks.Fixture("test"+suffix, replacement:true))
    {
        var target=Path.Combine(args[1]+suffix,path);Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.WriteAllBytes(target,bytes);
    }
    Directory.CreateDirectory(args[1] + ".json-folder");
    foreach (var (path, bytes) in JsonImportChecks.Fixture())
    {
        var target = Path.Combine(args[1] + ".json-folder", path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, bytes);
    }
    foreach (var (path, bytes) in JsonImportChecks.Fixture("test-json-browser"))
    {
        var target = Path.Combine(args[1] + ".json-browser-folder", path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, bytes);
    }
    foreach(var (path,bytes) in CatalogImportChecks.Fixture())
    {
        var target=Path.Combine(args[1]+".catalog-folder",path);Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.WriteAllBytes(target,bytes);
    }
}
if (args.Length == 2 && args[0] == "--archive")
{
    var document = DgtuImport.Parse(File.ReadAllBytes(args[1]));
    var report = DgtuImport.Report(document, emptyCatalog);
    Check(report.SourceRows == 29687 && report.Groups == 319 && report.SubgroupRows == 3174 && report.Replacements == 18 && !report.ConflictScanIncomplete, "Реальный снимок обработан с потерями или ограничением поиска.");
    Console.WriteLine(JsonSerializer.Serialize(new { report.SourceRows, report.Lessons, report.Groups, report.EmptyGroups, report.SubgroupRows, report.Replacements, report.ConflictCount, candidates = report.StreamCandidates.Length, report.IssuesTruncated }, DgtuImport.Json));
}
Console.WriteLine("Проверки импорта, потоков, подгрупп, сопоставлений и повреждений ZIP прошли.");
JsonImportChecks.Run();
CatalogImportChecks.Run();
if (args.Length == 2 && args[0] == "--json-folder")
{
    var folder = Path.GetFullPath(args[1]);
    var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(x => Path.GetRelativePath(folder, x).Replace('\\', '/'), File.ReadAllBytes);
    var document = JsonDatasetImport.Parse(files);
    var report = DgtuImport.Report(document, emptyCatalog);
    Check(report.SourceRows == 29684 && report.Groups == 319 && report.SubgroupRows == 3174 && !report.ConflictScanIncomplete, "Реальный JSON снимок обработан с потерями.");
    Console.WriteLine(JsonSerializer.Serialize(new { report.SourceRows, report.Groups, report.SubgroupRows, report.EmptyGroups, report.ConflictCount }, DgtuImport.Json));
}

ImportedLessonEditorChecks.Run();

ScheduleOccupancyChecks.Run();
ManualSuggestionChecks.Run();
await PublishedHistoryChecks.Run();
