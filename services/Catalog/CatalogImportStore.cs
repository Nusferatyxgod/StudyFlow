using System.IO.Compression;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

sealed class CatalogImportStore(NpgsqlDataSource source)
{
    private static async Task<(Dictionary<string,List<CatalogEntry>>,CatalogSourceBinding[])> ReadState(string sourceNamespace,NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        var data=new Dictionary<string,List<CatalogEntry>>();
        foreach(var kind in CatalogImportModel.Kinds)
        {
            await using var command=new NpgsqlCommand(CatalogStore.Select(kind)+" ORDER BY e.id",connection,tx);
            await using var reader=await command.ExecuteReaderAsync(ct);var rows=new List<CatalogEntry>();
            while(await reader.ReadAsync(ct)) rows.Add(CatalogStore.Read(reader));data[kind]=rows;
        }
        await using var bindings=new NpgsqlCommand("SELECT kind,external_id,catalog_id,original::text,namespace FROM catalog_source_bindings ORDER BY namespace,kind,external_id",connection,tx);
        await using var bindingReader=await bindings.ExecuteReaderAsync(ct);var result=new List<CatalogSourceBinding>();
        while(await bindingReader.ReadAsync(ct)) result.Add(new(bindingReader.GetString(0),bindingReader.GetString(1),bindingReader.GetInt32(2),JsonSerializer.Deserialize<JsonElement>(bindingReader.GetString(3)),bindingReader.GetString(4)));
        return (data,result.ToArray());
    }
    private static object View(CatalogImportPlan plan) => new { plan.Id,plan.Namespace,plan.Warnings,
        created=plan.Rows.Count(r=>r.Action=="create"),updated=plan.Rows.Count(r=>r.Action=="update"),unchanged=plan.Rows.Count(r=>r.Action=="unchanged"),conflicts=plan.Rows.Count(r=>r.Action=="conflict"),skipped=plan.Rows.Count(r=>r.Action=="skip"),
        rows=plan.Rows.Select(r=>new { r.Key,r.Kind,r.ExternalId,r.Input,r.TargetId,r.Before,r.Action,r.Candidates,r.Message }) };
    public async Task<IResult> Preview(HttpContext http,CancellationToken ct)
    {
        if(!http.Request.HasFormContentType) return Results.BadRequest(new { message="Выберите JSON справочников." });
        var form=await http.Request.ReadFormAsync(ct);var sourceNamespace=form["namespace"].ToString().Trim();
        if(form.Files.Count is <1 or >5 || form.Files.Sum(f=>f.Length)>CatalogImportModel.MaxBytes) return Results.BadRequest(new { message="Допустимо 1–5 файлов, до 16 МиБ." });
        var files=new Dictionary<string,byte[]>();
        foreach(var file in form.Files)
        {
            if(!CatalogImportModel.Kinds.Any(k=>file.FileName==k+".json")) throw new InvalidDataException("Выберите JSON справочников без папки: groups.json, teachers.json, subjects.json, rooms.json, equipment.json.");
            using var buffer=new MemoryStream();await file.CopyToAsync(buffer,ct);
            if(!files.TryAdd(file.FileName,buffer.ToArray())) throw new InvalidDataException("Повтор выбранного файла.");
        }
        var choices=string.IsNullOrEmpty(form["choices"]) ? new Dictionary<string,int>() : JsonSerializer.Deserialize<Dictionary<string,int>>(form["choices"].ToString(),CatalogImportModel.Json)??throw new InvalidDataException("Некорректные сопоставления.");
        await using var connection=await source.OpenConnectionAsync(ct);await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
        var (data,bindings)=await ReadState(sourceNamespace,connection,tx,ct);
        var plan=CatalogImportModel.Build(sourceNamespace,files,data,bindings,choices);
        using var archive=new MemoryStream();
        using(var zip=new ZipArchive(archive,ZipArchiveMode.Create,true)) foreach(var (name,bytes) in files.OrderBy(x=>x.Key))
        { using var entry=zip.CreateEntry(name).Open();entry.Write(bytes); }
        await using var save=new NpgsqlCommand("INSERT INTO catalog_import_plans(id,payload,archive) VALUES ($1,$2,$3)",connection,tx);
        save.Parameters.AddWithValue(plan.Id);save.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(plan,CatalogImportModel.Json));save.Parameters.AddWithValue(archive.ToArray());
        await save.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);return Results.Ok(View(plan));
    }
    public async Task<IResult> Confirm(Guid id,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);await using var tx=await connection.BeginTransactionAsync(ct);await CatalogStore.Lock(connection,tx,ct);
        CatalogImportPlan plan;
        await using(var read=new NpgsqlCommand("SELECT payload::text,applied FROM catalog_import_plans WHERE id=$1 FOR UPDATE",connection,tx))
        {
            read.Parameters.AddWithValue(id);await using var reader=await read.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct)) return Results.NotFound();
            if(reader.GetBoolean(1)) return Results.Ok(new { id,applied=true,message="Этот импорт уже применён. Повтор не меняет справочники." });
            plan=JsonSerializer.Deserialize<CatalogImportPlan>(reader.GetString(0),CatalogImportModel.Json)!;
        }
        if(plan.Rows.Any(r=>r.Action=="conflict")) return Results.Conflict(new { message="Разрешите конфликты сопоставления и повторите предпросмотр." });
        var (data,bindings)=await ReadState(plan.Namespace,connection,tx,ct);
        if(CatalogImportModel.Fingerprint(data,bindings)!=plan.Fingerprint) return Results.Conflict(new { message="Справочники изменились после просмотра. Подготовьте новый просмотр." });
        foreach(var row in plan.Rows.Where(r=>r.Action is "create" or "update"))
        {
            var saved=await CatalogStore.SaveInTransaction(row.Kind,row.TargetId,row.Input,connection,tx,ct)??throw new InvalidDataException("Сопоставленная запись удалена.");
            await using var bind=new NpgsqlCommand("INSERT INTO catalog_source_bindings(namespace,kind,external_id,catalog_id,original) VALUES ($1,$2,$3,$4,$5) ON CONFLICT(namespace,kind,external_id) DO UPDATE SET catalog_id=excluded.catalog_id,original=excluded.original",connection,tx);
            bind.Parameters.AddWithValue(plan.Namespace);bind.Parameters.AddWithValue(row.Kind);bind.Parameters.AddWithValue(row.ExternalId);bind.Parameters.AddWithValue(saved.Id);
            bind.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(row.Original,CatalogImportModel.Json));await bind.ExecuteNonQueryAsync(ct);
        }
        await using var complete=new NpgsqlCommand("UPDATE catalog_import_plans SET applied=true WHERE id=$1",connection,tx);complete.Parameters.AddWithValue(id);await complete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);return Results.Ok(new { id,applied=true,message="Справочники импортированы. Расписание и публикация не изменены." });
    }
    public async Task<IResult> Archive(Guid id,CancellationToken ct)
    {
        await using var command=source.CreateCommand("SELECT archive FROM catalog_import_plans WHERE id=$1");command.Parameters.AddWithValue(id);
        return await command.ExecuteScalarAsync(ct) is byte[] bytes ? Results.File(bytes,"application/zip",$"StudyFlow-catalog-source-{id}.zip") : Results.NotFound();
    }
}
