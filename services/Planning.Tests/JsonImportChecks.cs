using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

static class JsonImportChecks
{
    public static Dictionary<string, byte[]> Fixture(string datasetId = "test-json", bool replacement = false)
    {
        var files = new Dictionary<string, byte[]> { ["raw/test.json"] = "{\"data\":[{}, {}, {}]}"u8.ToArray() };
        JsonNode Node(string json) => JsonNode.Parse(json)!;
        object[] refs = [new { sourceId = "source:test", pointer = "/data/0" }];
        void Add(string kind, JsonNode items)
        {
            foreach (var item in items.AsArray()) item!["sourceRefs"] = JsonSerializer.SerializeToNode(refs);
            files[kind + ".json"] = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = "0.1", datasetId = "test-json", entityType = kind, items });
        }
        files["sources.json"] = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = "0.1", datasetId = "test-json", entityType = "sources", items = new[] {
            new { id = "source:test", rawFile = "raw/test.json", sha256 = Convert.ToHexString(SHA256.HashData(files["raw/test.json"])) } } });
        Add("faculties", Node("""[{"id":"faculty:test","shortName":"Тест"}]"""));
        Add("groups", Node("""[{"id":"group:one","name":"ИС-21","facultyId":"faculty:test","academicYear":"2026-2027","course":2,"studentCount":null,"subgroups":[{"id":"subgroup:one","number":"1","studentCount":null,"origin":"lessonLabel"}]},{"id":"group:two","name":"ИС-22","facultyId":"faculty:test","academicYear":"2026-2027","course":2,"studentCount":null,"subgroups":[]}]"""));
        Add("teachers", Node("""[{"id":"teacher:one","sourceId":"11","displayName":"Иванова А. В.","departmentName":null},{"id":"teacher:two","sourceId":null,"displayName":"Другой преподаватель","departmentName":null}]"""));
        Add("subjects", Node("""[{"id":"subject:one","sourceId":null,"name":"Базы данных"}]"""));
        Add("rooms", Node("""[{"id":"room:one","sourceId":null,"label":"Аудитория 201","number":null,"buildingId":null,"roomType":null,"capacity":null,"equipment":null},{"id":"room:two","sourceId":null,"label":"Аудитория 202","number":null,"buildingId":null,"roomType":null,"capacity":null,"equipment":null}]"""));
        Add("calendar", Node("""[{"id":"calendar:test","weekTypes":[{"id":"week:three","sourceId":"3","label":null}],"periods":[],"weekAssignments":[],"bellSchedules":[]}]"""));
        var lessons = Node("""[{"id":"lesson:one","sourceId":"row-one","subjectId":"subject:one","subjectLabel":"Лек Базы данных","lessonType":{"sourceId":null,"label":"Лек","code":"lecture"},"date":"2026-10-05","startsAt":"09:00","endsAt":"10:30","timezone":"Europe/Moscow","pairNumber":1,"weekTypeId":"week:three","teacherIds":["teacher:one"],"roomId":"room:one","participants":[{"groupId":"group:one","subgroupId":null,"sourceSubgroupNumber":0,"subgroupFromLabel":null,"effectiveSubgroupNumber":null}],"sharedLesson":{"status":"unconfirmed","sourceLinkId":null},"replacement":{"status":"unknown","replacesLessonId":null,"comment":null}}]""").AsArray();
        var second = lessons[0]!.DeepClone(); second["id"] = "lesson:two"; second["sourceId"] = "row-two"; second["participants"]![0]!["groupId"] = "group:two";
        lessons.Add(second);
        var third = lessons[0]!.DeepClone(); third["id"] = "lesson:three"; third["date"] = "2026-10-06";
        third["participants"]![0]!["subgroupId"] = "subgroup:one"; third["participants"]![0]!["subgroupFromLabel"] = "1"; third["participants"]![0]!["effectiveSubgroupNumber"] = "1";
        if (replacement) third["replacement"]!["status"] = "replaced";
        lessons.Add(third); Add("lessons", lessons);
        files["collection-report.json"] = "{\"schemaVersion\":\"0.1\",\"datasetId\":\"test-json\",\"completeForRequestedScope\":true,\"issues\":[]}"u8.ToArray();
        if (datasetId != "test-json") foreach (var key in files.Keys.Where(x => !x.StartsWith("raw/")).ToArray())
        {
            var node = JsonNode.Parse(files[key])!; node["datasetId"] = datasetId; files[key] = JsonSerializer.SerializeToUtf8Bytes(node);
        }
        Manifest(files, datasetId); return files;
    }
    private static void Manifest(Dictionary<string, byte[]> files, string datasetId = "test-json") => files["manifest.json"] = JsonSerializer.SerializeToUtf8Bytes(new {
        schemaVersion = "0.1", datasetId, academicYear = "2026-2027", timezone = "Europe/Moscow",
        files = files.Where(x => x.Key != "manifest.json").Select(x => new { path = x.Key, sha256 = Convert.ToHexString(SHA256.HashData(x.Value)), itemCount = (int?)null }).ToArray() });
    public static void Run()
    {
        void Check(bool ok, string reason) { if (!ok) throw new Exception(reason); }
        void Reject(Dictionary<string, byte[]> files, string reason) { try { JsonDatasetImport.Parse(files); } catch (InvalidDataException) { return; } throw new Exception(reason); }
        var valid = Fixture(); var document = JsonDatasetImport.Parse(valid);
        Check(document.Lessons.Length == 3 && document.Groups.Length == 2 && document.Lessons[2].Participants[0].Subgroup == 1, "JSON: потеряны строки или подгруппа.");
        Check(document.Lessons[0].WeekTypeId == 3 && document.Lessons[0].WeekTypeName is null, "JSON: неизвестная неделя изменена.");
        Check(document.Lessons[0].Source!.Value.GetProperty("id").GetString() == "lesson:one", "JSON: не сохранена исходная запись.");
        Check(DgtuImport.Candidates(document).Length == 1 && DgtuImport.Merge(document, [DgtuImport.Candidates(document)[0].Key]).Lessons.Length == 2, "JSON: подтверждение общей пары не работает.");
        Check(DgtuImport.Merge(document, [DgtuImport.Candidates(document)[0].Key]).Lessons[0].StreamConfirmed, "JSON: ручное подтверждение потока не сохранено.");
        Check(JsonDatasetImport.Pack(valid).SequenceEqual(JsonDatasetImport.Pack(valid.Reverse().ToDictionary())), "JSON: повтор зависит от порядка выбранных файлов.");
        var broken = Fixture(); broken["raw/test.json"] = "{}"u8.ToArray(); Reject(broken, "JSON: повреждённый источник принят.");
        broken = Fixture(); broken.Remove("raw/test.json"); Reject(broken, "JSON: пропущенный raw принят.");
        broken = Fixture(); broken["../outside"] = []; Reject(broken, "JSON: обход пути принят.");
        void Mutate(string file, Action<JsonNode> change)
        {
            broken = Fixture(); var node = JsonNode.Parse(broken[file])!; change(node); broken[file] = JsonSerializer.SerializeToUtf8Bytes(node); Manifest(broken);
        }
        Mutate("lessons.json", n => n["items"]![0]!["sourceRefs"]![0]!["pointer"] = "/missing"); Reject(broken, "JSON: неверный pointer принят.");
        Mutate("lessons.json", n => n["items"]![0]!["roomId"] = "room:missing"); Reject(broken, "JSON: отсутствующая аудитория принята.");
        Mutate("groups.json", n => n["datasetId"] = "foreign"); Reject(broken, "JSON: смешанные снимки приняты.");
        Mutate("lessons.json", n => n["items"]![0]!["teacherIds"] = JsonNode.Parse("[\"teacher:one\",\"teacher:two\"]"));
        var multiple = JsonDatasetImport.Parse(broken); var empty = new[] { "groups", "teachers", "subjects", "rooms", "equipment" }.ToDictionary(x => x, _ => Array.Empty<CatalogItem>());
        Check(DgtuImport.Report(multiple, empty).IssueCounts.ContainsKey("teachers") && DraftScheduler.Calculate(multiple, 1, [new("09:00", "10:30")], empty).Unplaced.Length == 3, "JSON: несколько преподавателей не должны рассчитываться как один.");
        Console.WriteLine("JSON 0.1: происхождение, подгруппы, потоки, повтор, повреждения и ссылки проверены.");
    }
}
