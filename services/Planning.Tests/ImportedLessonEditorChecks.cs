using System.Text.Json;
using StudyFlow.Shared;

static class ImportedLessonEditorChecks
{
    public static void Run()
    {
        var data = new Dictionary<string, CatalogItem[]> {
            ["groups"] = [new(1,"Группа",null,20,[],[]), new(2,"Другая",null,15,[],[])],
            ["subjects"] = [new(1,"Предмет",null,null,[],[])],
            ["teachers"] = [new(1,"Исходный",null,null,[],[1]),new(2,"Новый",null,null,[],[1]),new(3,"Не закреплён",null,null,[],[])],
            ["rooms"] = [new(1,"Исходная",40,null,[],[]),new(2,"Новая",40,null,[],[]),new(3,"Малая",10,null,[],[]),new(4,"Неизвестная",null,null,[],[])],
            ["equipment"] = []
        };
        var original = new ImportedLesson(1,"2026-10-05","09:00","10:30","лек Предмет","Предмет","лек",11,"Исходный","Исходная",1,"Все недели",1,false,[new(1,"Группа",0)],[0],[1]);
        var other = original with { Id=2, Participants=[new(2,"Другая",0)], Date="2026-10-06", SourceIndices=[1], SourceRowIds=[2] };
        var document = new ImportDocument(JsonSerializer.SerializeToElement(new{}),[new(1,"Группа",1,"Факультет","2026-2027",1),new(2,"Другая",1,"Факультет","2026-2027",1)],[original,other],[],[]);
        void Check(bool ok,string why) { if(!ok) throw new Exception(why); }
        void Reject(ImportDocument doc,int? teacher,int? room,string message)
        {
            try { ImportedLessonEditor.Assign(doc,original,original,teacher,room,data); }
            catch(InvalidDataException e) { Check(e.Message.Contains(message),e.Message); return; }
            throw new Exception("Правка должна быть отклонена: "+message);
        }
        var assigned = ImportedLessonEditor.Assign(document,original,original,2,2,data);
        Check(assigned.Teacher=="Новый" && assigned.Room=="Новая" && assigned.SourceTeacherId==11 && assigned.SourceIndices.SequenceEqual(original.SourceIndices),"Назначения должны сохранять исходное происхождение.");
        var changed = document with { Lessons=[assigned,other] };
        var mapped = DgtuImport.Map(changed,data);
        Check(mapped.Single(m=>m.Key==DgtuImport.TeacherKey(assigned)).CatalogId==2,"Назначение должно сопоставляться по ID.");
        var missingData = new Dictionary<string,CatalogItem[]>(data) { ["teachers"]=[data["teachers"][0]] };
        Check(DgtuImport.Map(changed,missingData).Single(m=>m.Key==DgtuImport.TeacherKey(assigned)).Status=="missing","Удалённый ID нельзя сопоставлять заново по имени.");
        Reject(document,3,null,"не закреплён"); Reject(document,999,null,"удалён"); Reject(document,null,3,"Недостаточно"); Reject(document,null,4,"Неизвестна");
        var conflict = document with { Lessons=[original,other with { Date=original.Date,Teacher="Новый",AssignedTeacherId=2 }] };
        Reject(conflict,2,null,"пересечение");
        // Уже существующий конфликт группы не должен скрывать новое пересечение преподавателя.
        Reject(conflict with { Lessons=[original,conflict.Lessons[1] with { Participants=original.Participants }] },2,null,"преподаватель");
        var blocked = document with { Availability=[new(Guid.NewGuid(),"rooms:catalog:2",original.Date,original.StartsAt,original.EndsAt,"Недоступна")] };
        Reject(blocked,null,2,"недоступны");
        var stream = original with { Participants=[new(1,"Группа",1),new(2,"Другая",0)] };
        var streamDocument=document with { Lessons=[stream] };
        data["rooms"]=[data["rooms"][0],data["rooms"][1] with { Capacity=30 },data["rooms"][2],data["rooms"][3]];
        try { ImportedLessonEditor.Assign(streamDocument,stream,stream,null,2,data); throw new Exception("Поток должен учитывать обе группы."); } catch(InvalidDataException) { }
        var snapshot=new ScheduleSnapshot(1,"Europe/Moscow",[]);
        var first=ImportPublicationModel.Build(Guid.Empty,1,document,snapshot);
        var published=ImportPublicationModel.Build(Guid.Empty,2,changed,first.Snapshot,[1]);
        Check(published.Changed==1 && published.Snapshot.Lessons.Single(l=>l.OriginKey=="import:"+Guid.Empty+":1").Teacher=="Новый" && published.Snapshot.Lessons.Single(l=>l.OriginKey=="import:"+Guid.Empty+":2")==first.Snapshot.Lessons.Single(l=>l.OriginKey=="import:"+Guid.Empty+":2"),"Публикация должна изменять только выбранную пару.");
        Console.WriteLine("Назначения импортированной пары: происхождение, ID, квалификация, вместимость, поток, доступность, пересечения и выборочная публикация проверены.");
    }
}
