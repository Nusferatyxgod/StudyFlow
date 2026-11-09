using System.Text.Json;
using Npgsql;
using StudyFlow.Shared;

sealed class OccupancyReader(PublishedClient published)
{
    public async Task<OccupancyResult> Check(NpgsqlConnection connection,NpgsqlTransaction tx,Dictionary<string,CatalogItem[]> data,
        OccupiedLesson candidate,OccupiedLesson? previous,Guid? draftId,int? manualId,CancellationToken ct)
    {
        var occupied=await Read(connection,tx,data,[candidate.Date],draftId,manualId,ct);
        return ScheduleOccupancy.Validate(candidate,previous,ExceptOwn(occupied,draftId,candidate.Id,manualId));
    }
    private static IEnumerable<OccupiedLesson> ExceptOwn(IEnumerable<OccupiedLesson> occupied,Guid? draftId,int lessonId,int? manualId)
    {
        var key=draftId is {} id?$"import:{id}:{lessonId}":manualId is {} mid?$"manual:{mid}":null;
        return occupied.Where(l=>key is null || l.OriginKey!=key);
    }
    public async Task<OccupancyResult> CheckImport(NpgsqlConnection connection,NpgsqlTransaction tx,Dictionary<string,CatalogItem[]> data,
        Guid draftId,ImportDocument previous,ImportDocument updated,int[] lessonIds,CancellationToken ct,bool allowPreviousConflicts=true)
    {
        var model=new ScheduleOccupancy(data);
        var mappings=DgtuImport.Map(updated,data).ToDictionary(x=>x.Key);
        var oldMappings=DgtuImport.Map(previous,data).ToDictionary(x=>x.Key);
        var old=previous.Lessons.ToDictionary(l=>l.Id);
        var selected=lessonIds.ToHashSet();
        bool Active(ImportedLesson l)=>DgtuImport.ValidTime(l) && l.Source?.GetProperty("replacement").GetProperty("status").GetString()!="cancelled";
        var candidates=updated.Lessons.Where(l=>selected.Contains(l.Id) && Active(l)).ToArray();
        var warnings=new HashSet<string>();
        if(updated.Lessons.Any(l=>selected.Contains(l.Id) && !DgtuImport.ValidTime(l)))
            warnings.Add("Есть занятия с некорректными датой или временем. Их занятость не проверена; исправьте данные в редакторе.");
        if(candidates.Length==0) return new(null,warnings.ToArray());
        var occupied=(await Read(connection,tx,data,candidates.Select(l=>l.Date).Distinct().ToArray(),draftId,null,ct)).ToLookup(l=>l.Date);
        var local=updated.Lessons.Where(Active).Select(l=>model.Imported("текущий черновик",l,mappings)).ToLookup(l=>l.Date);
        foreach(var lesson in candidates)
        {
            var candidate=model.Imported("текущий черновик",lesson,mappings);
            var baseline=allowPreviousConflicts && old.TryGetValue(lesson.Id,out var before) && Active(before)?model.Imported("текущий черновик",before,oldMappings):null;
            // Новая активная пара и результат расчёта проверяются строго; удалённая проекция не разрешает конфликт.
            if(baseline is null)
            {
                var localResult=ScheduleOccupancy.Validate(candidate,null,local[lesson.Date].Where(l=>l.Id!=lesson.Id));
                if(localResult.Error is {} error) return new($"Занятие №{lesson.Id}: {error}",[]);
                warnings.UnionWith(localResult.Warnings);
            }
            var result=ScheduleOccupancy.Validate(candidate,baseline,ExceptOwn(occupied[lesson.Date],draftId,lesson.Id,null));
            if(result.Error is {} conflict) return new($"Занятие №{lesson.Id}: {conflict}",[]);
            warnings.UnionWith(result.Warnings);
        }
        return new(null,warnings.ToArray());
    }
    internal async Task<OccupiedLesson[]> Read(NpgsqlConnection connection,NpgsqlTransaction tx,Dictionary<string,CatalogItem[]> data,
        string[] dates,Guid? draftId,int? manualId,CancellationToken ct)
    {
        var selectedDates=dates.ToHashSet();
        var model=new ScheduleOccupancy(data);
        var occupied=new List<OccupiedLesson>();
        await using(var cmd=new NpgsqlCommand("SELECT id,name,payload::text FROM imported_drafts WHERE state='draft' AND ($1::uuid IS NULL OR id<>$1) AND EXISTS (SELECT 1 FROM jsonb_array_elements(payload->'lessons') lesson WHERE lesson->>'date'=ANY($2::text[]))",connection,tx))
        {
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,draftId is {} id?id:DBNull.Value);
            cmd.Parameters.AddWithValue(dates);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                var document=JsonSerializer.Deserialize<ImportDocument>(reader.GetString(2),DgtuImport.Json)!;
                var mappings=DgtuImport.Map(document,data).ToDictionary(x=>x.Key);
                foreach(var l in document.Lessons.Where(l=>selectedDates.Contains(l.Date) && DgtuImport.ValidTime(l) && l.Source?.GetProperty("replacement").GetProperty("status").GetString()!="cancelled"))
                    occupied.Add(model.Imported("черновик «"+reader.GetString(1)+"»",l,mappings));
            }
        }
        var manual=await PlanningStore.Read(connection,tx,ct);
        foreach(var l in manual.Where(l=>l.Id!=manualId && selectedDates.Contains(l.Input.Date.ToString("yyyy-MM-dd")))) occupied.Add(model.Manual(l));
        await using(var cmd=new NpgsqlCommand("SELECT id,payload::text FROM generated_drafts WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(payload) lesson WHERE lesson->>'date'=ANY($1::text[]))",connection,tx))
        {
            cmd.Parameters.AddWithValue(dates);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                var lessons=JsonSerializer.Deserialize<CalculatedLesson[]>(reader.GetString(1),DgtuImport.Json)!;
                var area="черновик расчёта «"+reader.GetGuid(0)+"»";
                var index=0;
                foreach(var lesson in lessons)
                {
                    index++;
                    if(selectedDates.Contains(lesson.Date.ToString("yyyy-MM-dd"))) occupied.Add(WorkloadCalculation.ToOccupancy(area,index,lesson,WorkloadCalculation.Origin(reader.GetGuid(0),lesson)));
                }
            }
        }
        var snapshot=await published.ReadDates(dates,ct);
        void AddSnapshot(ScheduleSnapshot s,string area)
        {
            foreach(var l in s.Lessons.Where(l=>selectedDates.Contains(l.Date) && l.ReplacementStatus!="cancelled"))
                occupied.Add(model.Published(area,l));
        }
        if(snapshot.Revision>0) AddSnapshot(snapshot,"опубликованное расписание");
        // Замороженная версия уже может доставляться после завершения транзакции Planning.
        await using(var cmd=new NpgsqlCommand("SELECT revision,payload::text FROM publications WHERE revision>$1 ORDER BY revision",connection,tx))
        {
            cmd.Parameters.AddWithValue(snapshot.Revision);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                var pending=JsonSerializer.Deserialize<ScheduleSnapshot>(reader.GetString(1),DgtuImport.Json)!;
                if(pending.BaseRevision is null || pending.BaseRevision==snapshot.Revision)
                    AddSnapshot(pending,"ожидающая публикация №"+reader.GetInt64(0));
            }
        }
        if(occupied.GroupBy(l=>l.Date).Any(day=>day.Count()>200000)) throw new InvalidDataException("Слишком много занятий на выбранную дату. Полная проверка не выполнена; разделите рабочие данные.");
        return occupied.ToArray();
    }
}
