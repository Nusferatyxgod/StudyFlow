using System.Security.Cryptography;
using System.Text.Json;

record CatalogSourceBinding(string Kind,string ExternalId,int CatalogId,JsonElement Original,string? Namespace=null);
record CatalogImportRow(string Key,string Kind,string ExternalId,CatalogInput Input,JsonElement Original,int? TargetId,
    CatalogEntry? Before,string Action,int[] Candidates,string? Message);
record CatalogImportPlan(Guid Id,string Namespace,string Fingerprint,CatalogImportRow[] Rows,string[] Warnings);
static class CatalogImportModel
{
    public const int MaxBytes=16*1024*1024;
    public static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static readonly string[] Kinds=["equipment","subjects","groups","teachers","rooms"];
    private static string? Text(JsonElement item,string key) => !item.TryGetProperty(key,out var value) || value.ValueKind==JsonValueKind.Null ? null : value.ValueKind==JsonValueKind.String ? value.GetString() : throw new InvalidDataException($"Поле {key} должно быть строкой или null.");
    private static int? Number(JsonElement item,string key) => !item.TryGetProperty(key,out var value) || value.ValueKind==JsonValueKind.Null ? null : value.ValueKind==JsonValueKind.Number && value.TryGetInt32(out var result) ? result : throw new InvalidDataException($"Поле {key} должно быть целым числом или null.");
    private static void UniqueProperties(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>();
            foreach(var property in value.EnumerateObject()) { if(!names.Add(property.Name)) throw new InvalidDataException("Повторяющиеся ключи JSON запрещены.");UniqueProperties(property.Value); }
        }
        else if(value.ValueKind==JsonValueKind.Array) foreach(var child in value.EnumerateArray()) UniqueProperties(child);
    }
    public static string Fingerprint(Dictionary<string,List<CatalogEntry>> data,CatalogSourceBinding[] bindings) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { data,bindings },Json)));
    public static CatalogImportPlan Build(string sourceNamespace,Dictionary<string,byte[]> files,Dictionary<string,List<CatalogEntry>> data,
        CatalogSourceBinding[] bindings,Dictionary<string,int> choices)
    {
        if(string.IsNullOrWhiteSpace(sourceNamespace) || sourceNamespace.Trim().Length>80) throw new InvalidDataException("Укажите постоянное название источника до 80 символов, например dgtu.");
        if(files.Count is <1 or >5 || files.Values.Sum(x=>(long)x.Length)>MaxBytes) throw new InvalidDataException("Выберите 1–5 JSON справочников, суммарно до 16 МиБ.");
        var rows=new List<CatalogImportRow>();var warnings=new HashSet<string>();var keys=new HashSet<string>();string? dataset=null;
        foreach(var (filename,bytes) in files.OrderBy(x=>x.Key))
        {
            var kind=filename.EndsWith(".json",StringComparison.Ordinal) ? filename[..^5] : "";
            if(!Kinds.Contains(kind)) throw new InvalidDataException("Допустимы только groups.json, teachers.json, subjects.json, rooms.json и equipment.json. Выбирайте сами файлы, а не весь снимок.");
            using var document=JsonDocument.Parse(bytes);var root=document.RootElement;UniqueProperties(root);
            if(Text(root,"schemaVersion")!="0.1" || Text(root,"entityType")!=kind || string.IsNullOrWhiteSpace(Text(root,"datasetId"))) throw new InvalidDataException($"Неверная оболочка JSON 0.1 в {filename}.");
            dataset??=Text(root,"datasetId");if(dataset!=Text(root,"datasetId")) throw new InvalidDataException("Все выбранные справочники должны иметь один datasetId.");
            if(!root.TryGetProperty("items",out var items) || items.ValueKind!=JsonValueKind.Array) throw new InvalidDataException("Отсутствует массив items.");
            foreach(var item in items.EnumerateArray())
            {
                var externalId=Text(item,"id");if(string.IsNullOrWhiteSpace(externalId) || externalId.Length>200) throw new InvalidDataException("Исходный ID обязателен, до 200 символов.");
                var key=kind+":"+externalId;if(!keys.Add(key)) throw new InvalidDataException("Повтор исходного ID в справочнике.");
                if(rows.Count>=10000) throw new InvalidDataException("За один импорт допустимо до 10000 записей.");
                var label=Text(item,kind=="teachers"?"displayName":kind=="rooms"?"label":"name")?.Trim();
                var roomType=kind=="rooms"?Text(item,"roomType"):null;
                if(roomType is not (null or "Лекционная" or "Компьютерная" or "Лаборатория" or "Практическая" or "Смешанная" or "Спортивная" or "Универсальная")) { warnings.Add("Неизвестные типы аудиторий сохранены в оригинале; тип Catalog остаётся неизвестным.");roomType=null; }
                bool equipmentKnown=kind!="rooms";
                if(kind=="rooms" && item.TryGetProperty("equipment",out var equipment) && equipment.ValueKind!=JsonValueKind.Null)
                {
                    if(equipment.ValueKind!=JsonValueKind.Array) throw new InvalidDataException("equipment должен быть массивом или null.");
                    equipmentKnown=equipment.GetArrayLength()==0;
                    if(!equipmentKnown) warnings.Add("Связи оборудования из JSON пока сохраняются только в оригинале. Заполните их вручную; оснащение не считается проверенным.");
                }
                var incoming=new CatalogInput(label,kind=="rooms"?Number(item,"capacity"):null,roomType,kind=="groups"?Number(item,"studentCount"):null,kind=="subjects"?Text(item,"code")?.Trim():null,[],[],equipmentKnown);
                var candidates=data[kind].Where(x=>x.Name==label?.Trim()).Select(x=>x.Id).ToArray();
                var binding=bindings.SingleOrDefault(b=>b.Kind==kind && b.ExternalId==externalId && (b.Namespace is null || b.Namespace==sourceNamespace.Trim()));
                var target=binding is null?null:data[kind].FirstOrDefault(e=>e.Id==binding.CatalogId);
                var skip=false;var explicitNew=false;
                if(choices.TryGetValue(key,out var choice))
                {
                    skip=choice==0;explicitNew=choice==-1;
                    if(choice<-1) throw new InvalidDataException("Некорректное сопоставление.");
                    target=choice>0 ? data[kind].FirstOrDefault(x=>x.Id==choice)??throw new InvalidDataException("Выбранная запись Catalog отсутствует.") : null;
                }
                string? message=CatalogStore.Validate(kind,incoming);
                var input=target is null?incoming:incoming with { Capacity=incoming.Capacity??target.Capacity,RoomType=incoming.RoomType??target.RoomType,StudentCount=incoming.StudentCount??target.StudentCount,Code=incoming.Code??target.Code,EquipmentIds=target.EquipmentIds,SubjectIds=target.SubjectIds,EquipmentKnown=target.EquipmentKnown };
                var action=skip?"skip":message is not null?"conflict":target is null && candidates.Length>0 && !(explicitNew && kind=="teachers")?"conflict":target is null?"create":"update";
                if(!skip && kind=="groups" && target is not null && Text(item,"academicYear") is {} year && bindings.Any(b=>b.Kind=="groups" && b.CatalogId==target.Id && Text(b.Original,"academicYear") is {} previousYear && year!=previousYear))
                { action="conflict";message="У сопоставленной группы другой учебный год. Годы нельзя смешивать; полноценная модель учебных периодов ещё не реализована."; }
                if(action=="conflict" && message is null) message="Совпадение имени требует выбора существующей записи или пропуска; однофамильцев нельзя объединять автоматически.";
                if(target is not null && kind!="teachers" && data[kind].Any(x=>x.Id!=target.Id && x.Name==input.Name?.Trim())) { action="conflict";message="Название уже занято другой записью."; }
                if(target is not null && kind=="subjects" && input.Code is not null && data[kind].Any(x=>x.Id!=target.Id && x.Code==input.Code.Trim())) { action="conflict";message="Код дисциплины уже занят."; }
                if(target is null && kind=="subjects" && input.Code is not null && data[kind].Any(x=>x.Code==input.Code.Trim())) { action="conflict";message="Код дисциплины уже занят; выберите существующую запись."; }
                if(action=="update" && binding is not null && JsonSerializer.Serialize(input,Json)==JsonSerializer.Serialize(new CatalogInput(target!.Name,target.Capacity,target.RoomType,target.StudentCount,target.Code,target.EquipmentIds,target.SubjectIds,target.EquipmentKnown),Json) && JsonElement.DeepEquals(binding.Original,item)) action="unchanged";
                rows.Add(new(key,kind,externalId,input,item.Clone(),target?.Id,target,action,candidates,message));
            }
        }
        if(choices.Keys.Any(x=>!keys.Contains(x))) throw new InvalidDataException("Сопоставление ссылается на отсутствующую строку.");
        var duplicateTargets=rows.Where(r=>r.TargetId is not null && r.Action is "update" or "unchanged").GroupBy(r=>(r.Kind,r.TargetId))
            .Where(g=>g.Select(r=>JsonSerializer.Serialize(r.Input,Json)).Distinct().Count()>1).SelectMany(g=>g.Select(r=>r.Key)).ToHashSet();
        var duplicateNames=rows.Where(r=>r.Action=="create" && r.Kind!="teachers").GroupBy(r=>(r.Kind,r.Input.Name)).Where(g=>g.Count()>1).SelectMany(g=>g.Select(r=>r.Key)).ToHashSet();
        var duplicateCodes=rows.Where(r=>r.Action is "create" or "update" && r.Kind=="subjects" && r.Input.Code is not null).GroupBy(r=>r.Input.Code!.Trim()).Where(g=>g.Count()>1).SelectMany(g=>g.Select(r=>r.Key)).ToHashSet();
        for(int i=0;i<rows.Count;i++) if(duplicateTargets.Contains(rows[i].Key) || duplicateNames.Contains(rows[i].Key) || duplicateCodes.Contains(rows[i].Key)) rows[i]=rows[i] with { Action="conflict",Message="Несколько строк претендуют на одну запись. Уточните сопоставления или пропустите лишние строки." };
        warnings.Add("Импорт меняет только справочники после подтверждения. Расписание и публикация сохраняются. Неизвестные поля не заменяют известные значения; квалификация преподавателей из готового расписания не выводится.");
        warnings.Add("Факультет, курс, учебный год, подгруппы, площадки и прочие дополнительные поля сохраняются в оригиналах, но пока не являются рабочими полями Catalog. Ссылки sourceRefs сохранены; исходные ответы API и достоверность сведений этой операцией не проверяются.");
        return new(Guid.NewGuid(),sourceNamespace.Trim(),Fingerprint(data,bindings),rows.ToArray(),warnings.ToArray());
    }
}
