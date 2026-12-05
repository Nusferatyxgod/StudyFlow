using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record LessonRequirement(string Kind,string[] Equipment,string? Software=null);
record FieldEvidence(string Field,string Value,string SourceUrl,string CheckedOn);
record Characteristics(string Status,string Reason,string[] Fields,int? ComputerCount=null,string? Profile=null,LessonRequirement[]? Requirements=null,FieldEvidence[]? Evidence=null);
static class CharacteristicRoutes
{
    public static void Map(RouteGroupBuilder routes)
    {
        routes.MapPut("/{kind}/{id:int}/characteristics",async Task<IResult> (string kind,int id,Characteristics input,bool? onlyIfAbsent,NpgsqlDataSource source,CancellationToken ct)=>
        {
            if(!CatalogStore.Known(kind)) return Results.NotFound();
            var fields=new[] { "capacity","roomType","equipmentIds","equipmentKnown","studentCount","subjectIds","profile","computerCount","requirements" };
            if(input.Evidence?.Length>32 || (input.Evidence??[]).Any(e=>e is null || !fields.Contains(e.Field) || string.IsNullOrWhiteSpace(e.Value) || e.Value.Length>1000 || e.SourceUrl is null || e.SourceUrl.Length>2000 || !Uri.TryCreate(e.SourceUrl,UriKind.Absolute,out var url) || url.Scheme!="https" || !DateOnly.TryParseExact(e.CheckedOn,"yyyy-MM-dd",out _)))
                return Results.BadRequest(new { message="Для сведений укажите поле, значение, HTTPS-источник и дату проверки." });
            if(input.Status is not ("test" or "observed" or "confirmed") || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length>2000 || input.Fields is null || input.Fields.Length>20 || input.Fields.Any(x=>!fields.Contains(x)) || input.ComputerCount is <0 or >10000 || (input.ComputerCount is not null && kind!="rooms") || (input.Requirements is not null && kind!="subjects") || input.Profile?.Length>150 || input.Requirements?.Length>3 || (input.Requirements??[]).Any(r=>r is null || r.Kind is not ("lecture" or "practice" or "laboratory") || r.Equipment is null || r.Equipment.Length>30 || r.Equipment.Any(e=>string.IsNullOrWhiteSpace(e)||e.Length>150) || r.Software?.Length>500) || (input.Requirements??[]).Select(r=>r.Kind).Distinct().Count()!=(input.Requirements?.Length??0))
                return Results.BadRequest(new { message="Некорректные характеристики или сведения об их происхождении." });
            await using var connection=await source.OpenConnectionAsync(ct);
            await using var tx=await connection.BeginTransactionAsync(ct);
            await CatalogStore.Lock(connection,tx,ct);
            await using(var exists=new NpgsqlCommand(CatalogStore.Select(kind)+" WHERE e.id=$1",connection,tx))
            {
                exists.Parameters.AddWithValue(id);
                if(await exists.ExecuteScalarAsync(ct) is null) return Results.NotFound();
            }
            var conflict=onlyIfAbsent==true ? "DO NOTHING" : "DO UPDATE SET payload=excluded.payload";
            await using var save=new NpgsqlCommand("INSERT INTO catalog_characteristics(kind,catalog_id,payload) VALUES ($1,$2,$3) ON CONFLICT(kind,catalog_id) "+conflict,connection,tx);
            save.Parameters.AddWithValue(kind);save.Parameters.AddWithValue(id);
            save.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(input,CatalogImportModel.Json));
            if(await save.ExecuteNonQueryAsync(ct)==0)
                return Results.Conflict(new { message="Характеристики уже заполнены. Существующие сведения не изменены." });
            await tx.CommitAsync(ct);return Results.Ok(input);
        });
    }
}
