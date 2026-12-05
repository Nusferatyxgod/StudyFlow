using Npgsql;
using NpgsqlTypes;
record CatalogInput(string? Name,int? Capacity=null,string? RoomType=null,int? StudentCount=null,string? Code=null,int[]? EquipmentIds=null,int[]? SubjectIds=null,bool EquipmentKnown=true,int[]? TeacherIds=null,int[]? ExpectedTeacherIds=null);
record CatalogEntry(int Id,string Name,int? Capacity,string? RoomType,int? StudentCount,string? Code,int[] EquipmentIds,int[] SubjectIds,bool EquipmentKnown=true,string[]? SourceIds=null,Characteristics? Characteristics=null,int[]? TeacherIds=null);
sealed class CatalogConflictException(string message) : Exception(message);
sealed class CatalogStore(NpgsqlDataSource source)
{
    private static readonly Dictionary<string,string> Tables=new() { ["rooms"]="rooms",["groups"]="student_groups",["teachers"]="teachers",["subjects"]="subjects",["equipment"]="equipment" };
    public static bool Known(string kind)=>Tables.ContainsKey(kind);
    public static string? Validate(string kind,CatalogInput input)
    {
        if(string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length>150) return "Название должно содержать от 1 до 150 символов.";
        if(kind=="rooms" && !input.Name.Any(char.IsLetterOrDigit)) return "Укажите номер или название реальной аудитории. Обозначения из одних символов (+, -, ?) не являются аудиториями.";
        if(kind=="rooms" && (input.Capacity is <1 or >10000 || input.RoomType is not (null or "Лекционная" or "Компьютерная" or "Лаборатория" or "Практическая" or "Смешанная" or "Спортивная" or "Универсальная"))) return "Вместимость — 1–10000 или неизвестна; тип аудитории — из списка или неизвестен.";
        if(kind=="groups" && input.StudentCount is <1 or >10000) return "Численность группы — 1–10000 или неизвестна.";
        if(kind=="subjects" && input.Code is not null && (string.IsNullOrWhiteSpace(input.Code) || input.Code.Trim().Length>50)) return "Код дисциплины — 1–50 символов или неизвестен.";
        if((input.EquipmentIds?.Length??0)>100 || (input.SubjectIds?.Length??0)>100 || (input.EquipmentIds??[]).Concat(input.SubjectIds??[]).Any(x=>x<=0)) return "Некорректные идентификаторы связанных записей.";
        if(kind!="rooms" && (input.Capacity is not null || input.RoomType is not null || (input.EquipmentIds?.Length??0)>0)) return "Параметры аудитории допустимы только для аудиторий.";
        if(kind!="groups" && input.StudentCount is not null) return "Численность допустима только для групп.";
        if(kind!="subjects" && input.Code is not null) return "Код допустим только для дисциплин.";
        if(kind!="teachers" && (input.SubjectIds?.Length??0)>0) return "Список дисциплин допустим только для преподавателей.";
        if((input.TeacherIds?.Length??0)>1000 || (input.ExpectedTeacherIds?.Length??0)>1000 || (input.TeacherIds??[]).Concat(input.ExpectedTeacherIds??[]).Any(x=>x<=0)) return "Некорректные идентификаторы преподавателей.";
        if(kind!="subjects" && ((input.TeacherIds?.Length??0)>0 || input.ExpectedTeacherIds is not null)) return "Закрепление преподавателей допустимо только для дисциплин.";
        if(input.ExpectedTeacherIds is not null && input.TeacherIds is null) return "Укажите новый список закреплённых преподавателей.";
        return null;
    }
    public async Task<List<CatalogEntry>> ListAsync(string kind,CancellationToken ct)
    {
        await using var cmd=source.CreateCommand(Select(kind)+" ORDER BY e.name,e.id");
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var entries=new List<CatalogEntry>();
        while(await reader.ReadAsync(ct)) entries.Add(Read(reader));
        return entries;
    }
    public async Task<Dictionary<string,List<CatalogEntry>>> SnapshotAsync(CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        var result=new Dictionary<string,List<CatalogEntry>>();
        foreach(var kind in Tables.Keys)
        {
            await using var cmd=new NpgsqlCommand(Select(kind)+" ORDER BY e.id",connection,tx);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            var entries=new List<CatalogEntry>();
            while(await reader.ReadAsync(ct))entries.Add(Read(reader));
            result[kind]=entries;
        }
        await using(var cmd=new NpgsqlCommand("SELECT kind,catalog_id,external_id FROM catalog_source_bindings ORDER BY kind,catalog_id,external_id",connection,tx))
        await using(var reader=await cmd.ExecuteReaderAsync(ct))
        {
            var ids=new Dictionary<(string,int),List<string>>();
            while(await reader.ReadAsync(ct))
            {
                var key=(reader.GetString(0),reader.GetInt32(1));
                if(!ids.TryGetValue(key,out var list)) ids[key]=list=[];
                list.Add(reader.GetString(2));
            }
            foreach(var kind in result.Keys.ToArray()) result[kind]=result[kind].Select(e=>e with { SourceIds=ids.GetValueOrDefault((kind,e.Id))?.Distinct().ToArray() ?? [] }).ToList();
        }
        await tx.CommitAsync(ct);return result;
    }
    internal static string Select(string kind)
    {
        var capacity=kind=="rooms" ? "e.capacity" : "NULL::integer";
        var roomType=kind=="rooms" ? "e.room_type" : "NULL::text";
        var count=kind=="groups" ? "e.student_count" : "NULL::integer";
        var code=kind=="subjects" ? "e.code" : "NULL::text";
        var equipment=kind=="rooms" ? "ARRAY(SELECT equipment_id FROM room_equipment WHERE room_id=e.id ORDER BY equipment_id)" : "ARRAY[]::integer[]";
        var subjects=kind=="teachers" ? "ARRAY(SELECT subject_id FROM teacher_subjects WHERE teacher_id=e.id ORDER BY subject_id)" : "ARRAY[]::integer[]";
        var teachers=kind=="subjects" ? "ARRAY(SELECT teacher_id FROM teacher_subjects WHERE subject_id=e.id ORDER BY teacher_id)" : "ARRAY[]::integer[]";
        var known=kind=="rooms" ? "e.equipment_known" : "true";
        return $"SELECT e.id,e.name,{capacity},{roomType},{count},{code},{equipment},{subjects},{known},(SELECT payload::text FROM catalog_characteristics WHERE kind='{kind}' AND catalog_id=e.id),{teachers} FROM {Tables[kind]} e";
    }
    internal static CatalogEntry Read(NpgsqlDataReader r)=>new(r.GetInt32(0),r.GetString(1),r.IsDBNull(2)?null:r.GetInt32(2),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetInt32(4),r.IsDBNull(5)?null:r.GetString(5),r.GetFieldValue<int[]>(6),r.GetFieldValue<int[]>(7),r.GetBoolean(8),Characteristics:r.IsDBNull(9)?null:System.Text.Json.JsonSerializer.Deserialize<Characteristics>(r.GetString(9),CatalogImportModel.Json),TeacherIds:r.GetFieldValue<int[]>(10));
    internal static async Task Lock(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    { await using var command=new NpgsqlCommand("SELECT pg_advisory_xact_lock(402003)",connection,tx);await command.ExecuteNonQueryAsync(ct); }
    public async Task<CatalogEntry?> SaveAsync(string kind,int? id,CatalogInput input,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await Lock(connection,tx,ct);
        var result=await SaveInTransaction(kind,id,input,connection,tx,ct);
        await tx.CommitAsync(ct);return result;
    }
    internal static async Task<CatalogEntry?> SaveInTransaction(string kind,int? id,CatalogInput input,NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        if(kind=="subjects" && id is not null && input.TeacherIds is not null)
        {
            await using var current=new NpgsqlCommand(Select(kind)+" WHERE e.id=$1",connection,tx);
            current.Parameters.AddWithValue(id.Value);
            await using var reader=await current.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct)) return null;
            var teacherIds=Read(reader).TeacherIds??[];
            if(input.ExpectedTeacherIds is null || !teacherIds.SequenceEqual(input.ExpectedTeacherIds.Distinct().Order()))
                throw new CatalogConflictException("Закрепления преподавателей изменились. Обновите справочники и откройте дисциплину заново.");
        }
        var columns=new List<string>{"name"}; var values=new List<(object Value,NpgsqlDbType Type)>{(input.Name!.Trim(),NpgsqlDbType.Text)};
        if(kind=="rooms") { columns.AddRange(["capacity","room_type","equipment_known"]); values.AddRange([(input.Capacity is {} capacity?capacity:DBNull.Value,NpgsqlDbType.Integer),(input.RoomType is {} type?type:DBNull.Value,NpgsqlDbType.Text),(input.EquipmentKnown,NpgsqlDbType.Boolean)]); }
        if(kind=="groups") { columns.Add("student_count"); values.Add((input.StudentCount is {} count?count:DBNull.Value,NpgsqlDbType.Integer)); }
        if(kind=="subjects") { columns.Add("code"); values.Add((input.Code is {} code?code.Trim():DBNull.Value,NpgsqlDbType.Text)); }
        var sql=id is null ? $"INSERT INTO {Tables[kind]}({string.Join(',',columns)}) VALUES ({string.Join(',',Enumerable.Range(1,values.Count).Select(x=>$"${x}"))}) RETURNING id" : $"UPDATE {Tables[kind]} SET {string.Join(',',columns.Select((name,index)=>$"{name}=${index+1}"))} WHERE id=${values.Count+1} RETURNING id";
        await using var save=new NpgsqlCommand(sql,connection,tx);
        foreach(var value in values) save.Parameters.AddWithValue(value.Type,value.Value);
        if(id is not null) save.Parameters.AddWithValue(id.Value);
        var saved=await save.ExecuteScalarAsync(ct); if(saved is not int entryId) return null;
        if(kind=="rooms" || kind=="teachers" && input.SubjectIds is not null || kind=="subjects" && input.TeacherIds is not null)
        {
            var table=kind=="rooms"?"room_equipment":"teacher_subjects";
            var owner=kind=="rooms"?"room_id":kind=="subjects"?"subject_id":"teacher_id";
            var related=kind=="rooms"?"equipment_id":kind=="subjects"?"teacher_id":"subject_id";
            var ids=(kind=="rooms"?input.EquipmentIds:kind=="subjects"?input.TeacherIds:input.SubjectIds)??[];
            await using var clear=new NpgsqlCommand($"DELETE FROM {table} WHERE {owner}=$1",connection,tx);
            clear.Parameters.AddWithValue(entryId);
            await clear.ExecuteNonQueryAsync(ct);
            await using var links=new NpgsqlCommand($"INSERT INTO {table}({owner},{related}) SELECT $1, unnest($2::integer[])",connection,tx);
            links.Parameters.AddWithValue(entryId); links.Parameters.AddWithValue(NpgsqlDbType.Array|NpgsqlDbType.Integer,ids.Distinct().ToArray());
            await links.ExecuteNonQueryAsync(ct);
        }
        await using var read=new NpgsqlCommand(Select(kind)+" WHERE e.id=$1",connection,tx);
        read.Parameters.AddWithValue(entryId);
        CatalogEntry entry;
        await using(var reader=await read.ExecuteReaderAsync(ct)) { await reader.ReadAsync(ct); entry=Read(reader); }
        return entry;
    }
    public async Task<bool> DeleteAsync(string kind,int id,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);await Lock(connection,tx,ct);
        await using var cmd=new NpgsqlCommand($"DELETE FROM {Tables[kind]} WHERE id=$1",connection,tx);
        cmd.Parameters.AddWithValue(id);var result=await cmd.ExecuteNonQueryAsync(ct)>0;
        await using var clear=new NpgsqlCommand("DELETE FROM catalog_characteristics WHERE kind=$1 AND catalog_id=$2",connection,tx);
        clear.Parameters.AddWithValue(kind);clear.Parameters.AddWithValue(id);await clear.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);return result;
    }
}

