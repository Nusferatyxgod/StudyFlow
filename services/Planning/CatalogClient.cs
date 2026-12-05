using System.Net.Http.Headers;
using System.Net.Http.Json;
using StudyFlow.Shared;
record CatalogItem(int Id,string Name,int? Capacity,int? StudentCount,int[] EquipmentIds,int[] SubjectIds,bool EquipmentKnown=true,string[]? SourceIds=null,string? RoomType=null);
sealed class CatalogClient(IHttpClientFactory clients)
{
    public async Task<Dictionary<string,CatalogItem[]>> ReadAsync(HttpContext http,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"api/catalog/snapshot");
        request.Headers.Authorization=AuthenticationHeaderValue.Parse(http.Request.Headers.Authorization.ToString());
        using var response=await clients.CreateClient("catalog").SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Dictionary<string,CatalogItem[]>>(ct)
            ?? throw new HttpRequestException("Empty catalogue snapshot");
    }
    public static string? Validate(LessonInput input,Dictionary<string,CatalogItem[]> data,bool allowUnknownCapacity=false)
    {
        CatalogItem? Find(string kind,int id)=>data[kind].FirstOrDefault(x=>x.Id==id);
        var group=Find("groups",input.GroupId); var teacher=Find("teachers",input.TeacherId);
        var subject=Find("subjects",input.SubjectId); var room=Find("rooms",input.RoomId);
        if(group is null || teacher is null || subject is null || room is null) return "Связанная запись удалена или не существует. Обновите справочники.";
        if(!teacher.SubjectIds.Contains(input.SubjectId)) return "Преподаватель не ведёт выбранную дисциплину.";
        if(!allowUnknownCapacity && (room.Capacity is null || group.StudentCount is null)) return "Вместимость аудитории или численность группы неизвестна. Проверка вместимости невозможна; уточните справочники.";
        if(room.Capacity<group.StudentCount) return "В аудитории недостаточно мест для группы.";
        if((input.EquipmentIds?.Length??0)>0 && !room.EquipmentKnown) return "Оснащение аудитории неизвестно. Уточните его перед проверкой требований к оборудованию.";
        if((input.EquipmentIds??[]).Any(id=>Find("equipment",id) is null || !room.EquipmentIds.Contains(id))) return "В аудитории нет необходимого оборудования.";
        return null;
    }
    public static PublicLesson Public(DraftLesson lesson,Dictionary<string,CatalogItem[]> data)
    {
        var i=lesson.Input;
        string Name(string kind,int id)=>data[kind].Single(x=>x.Id==id).Name;
        return new(lesson.Id,Name("groups",i.GroupId),i.Date.ToString("dd.MM.yyyy"),i.StartsAt.ToString("HH:mm"),i.EndsAt.ToString("HH:mm"),Name("subjects",i.SubjectId),Name("teachers",i.TeacherId),Name("rooms",i.RoomId),i.Date.ToString("yyyy-MM-dd"),TeacherId:i.TeacherId,RoomId:i.RoomId,GroupId:i.GroupId);
    }
}
