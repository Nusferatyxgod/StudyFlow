using System.Text.Json;
using Npgsql;
using StudyFlow.Shared;

sealed class OccupancyReader(PublishedClient published)
{
    public async Task<OccupancyResult> Check(NpgsqlConnection connection,NpgsqlTransaction tx,Dictionary<string,CatalogItem[]> data,
        OccupiedLesson candidate,OccupiedLesson? previous,Guid? draftId,int? manualId,CancellationToken ct)
    {
        var model=new ScheduleOccupancy(data);
        var occupied=new List<OccupiedLesson>();
        await using(var cmd=new NpgsqlCommand("SELECT id,name,payload::text FROM imported_drafts WHERE state='draft' AND ($1::uuid IS NULL OR id<>$1) AND jsonb_path_exists(payload,'$.lessons[*] ? (@.date == $date)',jsonb_build_object('date',$2::text))",connection,tx))
        {
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Uuid,draftId is {} id?id:DBNull.Value);
            cmd.Parameters.AddWithValue(candidate.Date);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            while(await reader.ReadAsync(ct))
            {
                var document=JsonSerializer.Deserialize<ImportDocument>(reader.GetString(2),DgtuImport.Json)!;
                var mappings=DgtuImport.Map(document,data).ToDictionary(x=>x.Key);
                foreach(var l in document.Lessons.Where(l=>l.Date==candidate.Date && DgtuImport.ValidTime(l) && l.Source?.GetProperty("replacement").GetProperty("status").GetString()!="cancelled"))
                    occupied.Add(model.Imported("черновик «"+reader.GetString(1)+"»",l,mappings));
            }
        }
        var manual=await PlanningStore.Read(connection,tx,ct);
        foreach(var l in manual.Where(l=>l.Id!=manualId && l.Input.Date.ToString("yyyy-MM-dd")==candidate.Date)) occupied.Add(model.Manual(l));
        var snapshot=await published.Read(ct);
        bool Own(PublicLesson l)=>draftId is {} id ? l.OriginKey==$"import:{id}:{candidate.Id}" :
            manualId is {} mid && l.Id==mid && (l.OriginKey is null || l.OriginKey==$"manual:{mid}");
        void AddSnapshot(ScheduleSnapshot s,string area)
        {
            foreach(var l in s.Lessons.Where(l=>l.Date==candidate.Date && l.ReplacementStatus!="cancelled" && !Own(l)))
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
        if(occupied.Count>200000) throw new InvalidDataException("Слишком много занятий на выбранную дату. Полная проверка не выполнена; разделите рабочие данные.");
        return ScheduleOccupancy.Validate(candidate,previous,occupied);
    }
}
