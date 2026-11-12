using StudyFlow.Shared;

static class ScheduleOccupancyChecks
{
    public static void Run()
    {
        var data=new Dictionary<string,CatalogItem[]> {
            ["groups"]=[new(1,"Группа",null,20,[],[]),new(2,"Другая",null,20,[],[])],
            ["teachers"]=[new(1,"Новая фамилия",null,null,[],[]),new(2,"Второй",null,null,[],[])],
            ["rooms"]=[new(1,"101",40,null,[],[]),new(2,"102",40,null,[],[])],
            ["subjects"]=[],["equipment"]=[]
        };
        var model=new ScheduleOccupancy(data);
        var input=new LessonInput(1,1,1,1,new(2026,10,5),new(9,0),new(10,30));
        var candidate=model.Manual(new(1,input));
        var peer=model.Manual(new(2,input with {GroupId=2,RoomId=2}));
        void Check(bool value,string message) { if(!value) throw new Exception(message); }
        Check(ScheduleOccupancy.Validate(candidate,null,[peer]).Error?.Contains("преподаватель")==true,"Другой черновик должен занимать преподавателя.");
        Check(ScheduleOccupancy.Validate(candidate,null,[peer with {StartsAt="10:30",EndsAt="12:00"}]).Error is null,"Соседние интервалы не пересекаются.");
        Check(ScheduleOccupancy.Validate(candidate,null,[peer with {Date="2026-10-06"}]).Error is null,"Даты нельзя смешивать.");
        var publication=new PublicLesson(5,"Другая","05.10.2026","09:00","10:30","Предмет","Старая фамилия","102","2026-10-05",TeacherId:1,RoomId:2,GroupId:2);
        Check(ScheduleOccupancy.Validate(candidate,null,[model.Published("публикация",publication)]).Error?.Contains("преподаватель")==true,"Смена фамилии не должна освобождать ID преподавателя.");
        var sameName=publication with {Teacher="Новая фамилия",TeacherId=2};
        Check(ScheduleOccupancy.Validate(candidate,null,[model.Published("публикация",sameName)]).Error is null,"Разные ID однофамильцев нельзя склеивать.");
        var legacy=publication with {TeacherId=null,RoomId=null,GroupId=null,Teacher="Неизвестный"};
        Check(ScheduleOccupancy.Validate(candidate,null,[model.Published("старый снимок",legacy)]).Warnings.Length==1,"Неполное сопоставление должно дать предупреждение.");
        var uncertainLegacy=model.Published("старый снимок",legacy);
        Check(ScheduleOccupancy.Validate(candidate,null,[uncertainLegacy with {StartsAt="10:30",EndsAt="12:00"}]).Warnings.Length==0,"Неоднозначная соседняя пара не должна мешать проверке.");
        Check(ScheduleOccupancy.Validate(candidate,null,[uncertainLegacy with {StartsAt="12:00",EndsAt="13:30"}]).Warnings.Length==0,"Неоднозначная пара в другое время не должна мешать проверке.");
        Check(ScheduleOccupancy.Validate(candidate,null,[uncertainLegacy with {Date="2026-10-06"}]).Warnings.Length==0,"Неоднозначная пара в другую дату не должна мешать проверке.");
        Check(ScheduleOccupancy.Validate(candidate,null,[uncertainLegacy with {StartsAt="10:29",EndsAt="12:00"}]).Warnings.Length==1,"Даже минутное пересечение с неопознанным ресурсом требует предупреждения.");
        Check(ScheduleOccupancy.Validate(candidate with {Uncertain=true},null,[]).Warnings.Length==1,"Неопределённость самой пары должна сохраняться.");
        var duplicated=new Dictionary<string,CatalogItem[]>(data) { ["teachers"]=[data["teachers"][0],data["teachers"][1] with {Name="Новая фамилия"}] };
        var ambiguous=new ScheduleOccupancy(duplicated).Published("старый снимок",publication with {Teacher="Новая фамилия",TeacherId=null});
        Check(ScheduleOccupancy.Validate(candidate,null,[ambiguous]).Error?.Contains("Возможное")==true,"Неоднозначность должна обрабатываться консервативно.");
        var first=candidate with {Groups=[new(["groups:id:1"],1)]};
        var second=peer with {Groups=[new(["groups:id:1"],2)],Teachers=["teachers:id:2"]};
        Check(ScheduleOccupancy.Validate(first,null,[second]).Error is null,"Разные подгруппы допускаются параллельно.");
        Check(ScheduleOccupancy.Validate(first with {Groups=[new(["groups:id:1"],0)]},null,[second]).Error?.Contains("группа")==true,"Вся группа пересекается с любой подгруппой.");
        var old=candidate with {Teachers=["teachers:id:2"]};
        var occupied=peer with {Groups=candidate.Groups};
        Check(ScheduleOccupancy.Validate(candidate,old,[occupied]).Error?.Contains("преподаватель")==true,"Старый конфликт группы не скрывает новое пересечение преподавателя.");
        Console.WriteLine("Общая занятость: ID, переименование, однофамильцы, старые снимки, подгруппы и новые пересечения проверены.");
    }
}
