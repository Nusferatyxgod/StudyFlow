using System.Text.Json;
using StudyFlow.Shared;

static class CatalogImportChecks
{
    public static Dictionary<string,byte[]> Fixture() => new()
    {
        ["groups.json"]=File("groups","""[{"id":"group:new","name":"JSON группа","studentCount":null,"academicYear":"2026-2027","facultyId":"faculty:test","subgroups":[]},{"id":"group:existing","name":"ИС-21","studentCount":null}]"""),
        ["subjects.json"]=File("subjects","""[{"id":"subject:new","name":"JSON дисциплина","code":null}]"""),
        ["teachers.json"]=File("teachers","""[{"id":"teacher:new","displayName":"JSON преподаватель","departmentName":"Кафедра тест"}]"""),
        ["rooms.json"]=File("rooms","""[{"id":"room:new","label":"JSON аудитория","capacity":null,"roomType":null,"equipment":null,"number":"305","buildingId":"building:one"}]"""),
        ["equipment.json"]=File("equipment","""[{"id":"equipment:new","name":"JSON прибор"}]""")
    };
    private static byte[] File(string kind,string items)=>JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion="0.1",datasetId="catalog-test",entityType=kind,items=JsonSerializer.Deserialize<JsonElement>(items) });
    public static void Run()
    {
        static void Check(bool ok,string message) { if(!ok) throw new Exception(message); }
        var data=CatalogImportModel.Kinds.ToDictionary(k=>k,_=>new List<CatalogEntry>());
        data["groups"].Add(new(1,"ИС-21",null,null,20,null,[],[]));
        foreach(var label in new[] { "+", "(+)", "-", "?" }) {
            var malformed = new Dictionary<string,byte[]> { ["rooms.json"]=File("rooms",JsonSerializer.Serialize(new[] { new { id="room:placeholder",label } })) };
            var rejected=CatalogImportModel.Build("dgtu",malformed,data,[],[]);
            Check(rejected.Rows.Single().Action=="conflict","Заглушка аудитории должна блокироваться до импорта.");
            Check(CatalogStore.Validate("rooms",new CatalogInput(label)) is not null,"CRUD принял заглушку аудитории.");
        }
        Check(CatalogStore.Validate("rooms",new CatalogInput("Онлайн (ссылка)")) is null,"Дистанционная площадка ошибочно запрещена.");
        var plan=CatalogImportModel.Build("dgtu",Fixture(),data,[],[]);
        Check(plan.Rows.Count(r=>r.Action=="create")==5 && plan.Rows.Count(r=>r.Action=="conflict")==1,"Совпадение имени ошибочно объединено.");
        plan=CatalogImportModel.Build("dgtu",Fixture(),data,[],new() { ["groups:group:existing"]=1 });
        Check(plan.Rows.Single(r=>r.ExternalId=="group:existing").Input.StudentCount==20,"Неизвестное число затёрло известное.");
        Check(plan.Rows.Single(r=>r.Kind=="rooms").Input is { Capacity:null,RoomType:null,EquipmentKnown:false },"Характеристики аудитории выдуманы.");
        Check(plan.Rows.Single(r=>r.Kind=="subjects").Input.Code is null && plan.Rows.Single(r=>r.Kind=="teachers").Input.SubjectIds!.Length==0,"Код или квалификация выдуманы.");
        var row=plan.Rows.Single(r=>r.ExternalId=="group:new");
        data["groups"].Add(new(2,"JSON группа",null,null,null,null,[],[]));
        var repeat=CatalogImportModel.Build("dgtu",new() { ["groups.json"]=File("groups","""[{"id":"group:new","name":"JSON группа","studentCount":null,"academicYear":"2026-2027","facultyId":"faculty:test","subgroups":[]}]""") },data,[new("groups","group:new",2,row.Original)],[]);
        Check(repeat.Rows.Single().Action=="unchanged","Повтор создал новую запись.");
        var differentYear=CatalogImportModel.Build("other-source",new() { ["groups.json"]=File("groups","""[{"id":"group:other-year","name":"JSON группа","academicYear":"2027-2028"}]""") },data,[new("groups","group:new",2,row.Original,"dgtu")],new() { ["groups:group:other-year"]=2 });
        Check(differentYear.Rows.Single().Action=="conflict","Разные учебные годы смешаны при ручном сопоставлении.");
        var duplicate=CatalogImportModel.Build("dgtu",new() { ["subjects.json"]=File("subjects","""[{"id":"a","name":"А","code":"X"},{"id":"b","name":"Б","code":"X"}]""") },data,[],[]);
        Check(duplicate.Rows.All(r=>r.Action=="conflict"),"Повтор кода не показан до подтверждения.");
        data["subjects"].Add(new(1,"А",null,null,null,null,[],[]));
        var combined=CatalogImportModel.Build("dgtu",new() { ["subjects.json"]=File("subjects","""[{"id":"a","name":"А"},{"id":"b","name":"А"}]""") },data,[],new() { ["subjects:a"]=1,["subjects:b"]=1 });
        Check(combined.Rows.All(r=>r.Action=="update"),"Явное сопоставление одинаковых проекций с одной записью запрещено.");
        try { CatalogImportModel.Build("dgtu",new() { ["groups.json"]=File("groups","""[{"id":"x","name":"А"},{"id":"x","name":"Б"}]""") },data,[],[]);throw new Exception("Повтор ID принят."); } catch(InvalidDataException) { }
        var planning=data.ToDictionary(x=>x.Key,x=>x.Value.Select(e=>new CatalogItem(e.Id,e.Name,e.Capacity,e.StudentCount,e.EquipmentIds,e.SubjectIds,e.EquipmentKnown)).ToArray());
        planning["teachers"]=[new(1,"Т",null,null,[],[1])];planning["subjects"]=[new(1,"Д",null,null,[],[])];planning["rooms"]=[new(1,"А",null,null,[],[],false)];
        Check(CatalogClient.Validate(new LessonInput(2,1,1,1,new(2026,10,5),new(9,0),new(10,30)),planning)!.Contains("неизвестна"),"Неизвестная вместимость прошла проверку.");
        Console.WriteLine("Catalog JSON: сопоставления, неизвестные значения, сохранность известных данных, повторы, коды и проверка вместимости прошли.");
    }
}
