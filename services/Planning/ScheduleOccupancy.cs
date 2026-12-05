using StudyFlow.Shared;

record OccupiedGroup(string[] Keys,int Subgroup);
record OccupiedLesson(string Area,int Id,string Date,string StartsAt,string EndsAt,OccupiedGroup[] Groups,string[] Teachers,string[] Rooms,bool Uncertain=false,string? OriginKey=null);
record OccupancyResult(string? Error,string[] Warnings);

// ID имеет приоритет над подписью. Старые подписи сопоставляются консервативно.
sealed class ScheduleOccupancy(Dictionary<string,CatalogItem[]> catalog)
{
    internal const string UncertainWarning = "Часть ресурсов не сопоставлена однозначно. Проверка их занятости неполная; уточните справочники и сопоставления.";
    private readonly Dictionary<string,Dictionary<string,int[]>> names = catalog.ToDictionary(k=>k.Key,
        k=>k.Value.GroupBy(x=>x.Name.Trim(),StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.Select(x=>x.Id).ToArray(),StringComparer.OrdinalIgnoreCase));
    private string[] Keys(string kind,int? id,string name,ref bool uncertain)
    {
        if(id is {} known) return [$"{kind}:id:{known}"];
        if(names[kind].TryGetValue(name.Trim(),out var ids))
        {
            uncertain |= ids.Length!=1;
            return ids.Select(i=>$"{kind}:id:{i}").ToArray();
        }
        uncertain=true;
        return string.IsNullOrWhiteSpace(name)?[]:[$"{kind}:label:{name.Trim().ToUpperInvariant()}"];
    }
    public OccupiedLesson Imported(string area,ImportedLesson lesson,Dictionary<string,ImportMapping> mappings)
    {
        int? Id(string key)=>mappings.TryGetValue(key,out var m) && m.Status!="missing" ? m.CatalogId : null;
        bool uncertain=false;
        var groups=new List<OccupiedGroup>();
        foreach(var p in lesson.Participants) groups.Add(new(Keys("groups",Id(DgtuImport.GroupKey(p)),p.Name,ref uncertain),p.Subgroup));
        var teachers=Keys("teachers",lesson.AssignedTeacherId??Id(DgtuImport.TeacherKey(lesson)),lesson.Teacher,ref uncertain);
        var rooms=Keys("rooms",lesson.AssignedRoomId??Id(DgtuImport.RoomKey(lesson)),lesson.Room,ref uncertain);
        return new(area,lesson.Id,lesson.Date,lesson.StartsAt,lesson.EndsAt,groups.ToArray(),teachers,rooms,uncertain);
    }
    public OccupiedLesson Manual(DraftLesson lesson)
    {
        var i=lesson.Input;
        return new("ручной черновик",lesson.Id,i.Date.ToString("yyyy-MM-dd"),i.StartsAt.ToString("HH:mm"),i.EndsAt.ToString("HH:mm"),
            [new([$"groups:id:{i.GroupId}"],0)],[$"teachers:id:{i.TeacherId}"],[$"rooms:id:{i.RoomId}"]);
    }
    public OccupiedLesson Published(string area,PublicLesson lesson)
    {
        bool uncertain=false;
        var groups=new List<OccupiedGroup>();
        foreach(var p in lesson.Participants??[new(lesson.Group,0,lesson.GroupId)])
            groups.Add(new(Keys("groups",p.GroupId,p.Group,ref uncertain),p.Subgroup));
        var teachers=Keys("teachers",lesson.TeacherId,lesson.Teacher,ref uncertain);
        var rooms=Keys("rooms",lesson.RoomId,lesson.Room,ref uncertain);
        return new(area,lesson.Id,lesson.Date,lesson.StartsAt,lesson.EndsAt,groups.ToArray(),teachers,rooms,uncertain,lesson.OriginKey??$"manual:{lesson.Id}");
    }
    internal static bool Overlaps(string date,string start,string end,OccupiedLesson other) => date==other.Date &&
        string.CompareOrdinal(start,other.EndsAt)<0 && string.CompareOrdinal(other.StartsAt,end)<0;
    private static bool Overlaps(OccupiedLesson a,OccupiedLesson b) => Overlaps(a.Date,a.StartsAt,a.EndsAt,b);
    private static string[] Conflicts(OccupiedLesson a,OccupiedLesson b)
    {
        if(!Overlaps(a,b)) return [];
        var reasons=new List<string>();
        if(a.Teachers.Intersect(b.Teachers).Any()) reasons.Add("преподаватель");
        if(a.Rooms.Intersect(b.Rooms).Any()) reasons.Add("аудитория");
        if(a.Groups.Any(p=>b.Groups.Any(q=>p.Keys.Intersect(q.Keys).Any() && (p.Subgroup==0 || q.Subgroup==0 || p.Subgroup==q.Subgroup)))) reasons.Add("группа/подгруппа");
        return reasons.ToArray();
    }
    public static OccupancyResult Validate(OccupiedLesson candidate,OccupiedLesson? previous,IEnumerable<OccupiedLesson> occupied)
    {
        bool uncertain=candidate.Uncertain;
        foreach(var other in occupied)
        {
            // Неопознанный ресурс имеет значение только при пересечении по времени.
            if (!Overlaps(candidate,other)) continue;
            uncertain |= other.Uncertain;
            var added=Conflicts(candidate,other).Except(previous is null?[]:Conflicts(previous,other)).ToArray();
            if(added.Length>0) return new($"{(other.Uncertain||candidate.Uncertain?"Возможное пересечение":"Пересечение")} с занятием №{other.Id} ({other.Area}), {other.Date} {other.StartsAt}–{other.EndsAt}: {string.Join(", ",added)}.",[]);
        }
        return new(null,uncertain?[UncertainWarning]:[]);
    }
}
