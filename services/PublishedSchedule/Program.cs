using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;
var builder=WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128L * 1024 * 1024);
builder.Services.AddProblemDetails();builder.AddDatabase();
var key=builder.Configuration["Publication:Key"]??"";
if(key.Length<32)throw new InvalidOperationException("Publication__Key must contain at least 32 characters.");
var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
var app=builder.Build();app.UseExceptionHandler();app.MapDatabaseHealth();
await app.MigrateAsync(typeof(Program).Assembly);
async Task<ScheduleSnapshot?> Snapshot(NpgsqlDataSource source,CancellationToken ct)
{
    await using var cmd=source.CreateCommand("SELECT payload::text FROM public_snapshot WHERE singleton=true");
    return await cmd.ExecuteScalarAsync(ct) is string value?JsonSerializer.Deserialize<ScheduleSnapshot>(value,json):null;
}
bool Authorized(HttpContext http) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers["X-Publish-Key"].ToString())), SHA256.HashData(Encoding.UTF8.GetBytes(key)));
app.MapGet("/api/internal/snapshot", async Task<IResult> (HttpContext http, NpgsqlDataSource source, CancellationToken ct) =>
    Authorized(http) ? Results.Ok(await Snapshot(source, ct) ?? new ScheduleSnapshot(0, "Europe/Moscow", [])) : Results.Unauthorized());
app.MapPut("/api/internal/snapshot",async Task<IResult> (ScheduleSnapshot snapshot,HttpContext http,NpgsqlDataSource source,CancellationToken ct)=>
{
    var given=http.Request.Headers["X-Publish-Key"].ToString();
    if(!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)),SHA256.HashData(Encoding.UTF8.GetBytes(key))))return Results.Unauthorized();
    if(snapshot.Revision<=0 || snapshot.TimeZone!="Europe/Moscow" || snapshot.Lessons is null || snapshot.Lessons.Length>100000 || snapshot.Lessons.Any(x => x is null) || snapshot.Lessons.Select(x=>x.Id).Distinct().Count()!=snapshot.Lessons.Length)return Results.BadRequest();
    if (snapshot.Groups is not null && (snapshot.Groups.Length > 5000 || snapshot.Groups.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 150))) return Results.BadRequest();
    foreach(var lesson in snapshot.Lessons)
        if(lesson.Id<=0 || lesson.TeacherId is <=0 || lesson.RoomId is <=0 || lesson.GroupId is <=0 || lesson.Participants?.Any(p=>p?.GroupId is <=0)==true || string.IsNullOrWhiteSpace(lesson.Group) || lesson.Group.Length > 150 || new[]{lesson.Day,lesson.Subject,lesson.Teacher,lesson.Room}.Any(x=>x is null||x.Length>2000)
            || lesson.Participants is null && new[]{lesson.Day,lesson.Subject,lesson.Teacher,lesson.Room}.Any(x=>string.IsNullOrWhiteSpace(x)||x.Length>150)
            || lesson.Participants is not null && (lesson.Participants.Length is < 1 or > 500 || lesson.Participants.Any(p => p is null || string.IsNullOrWhiteSpace(p.Group) || p.Group.Length > 150 || p.Subgroup < 0))
            || !DateOnly.TryParseExact(lesson.Date,"yyyy-MM-dd",out var date) || date.Year<2000 || date.Year>2100
            || !TimeOnly.TryParseExact(lesson.StartsAt,"HH:mm",out var start) || !TimeOnly.TryParseExact(lesson.EndsAt,"HH:mm",out var end) || start>=end)return Results.BadRequest();
    var payload=JsonSerializer.Serialize(snapshot,json);
    var checksum=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(ct);
    await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(402002)",connection,tx))await gate.ExecuteNonQueryAsync(ct);
    long currentRevision = 0;
    await using(var read=new NpgsqlCommand("SELECT revision,checksum FROM public_snapshot WHERE singleton=true",connection,tx))
    await using(var reader=await read.ExecuteReaderAsync(ct))
    {
        if(await reader.ReadAsync(ct))
        {
            var previous=reader.GetInt64(0);
            currentRevision = previous;
            if(snapshot.Revision<previous || snapshot.Revision==previous && reader.GetString(1)!=checksum)return Results.Conflict();
            if(snapshot.Revision==previous)return Results.Ok(new {revision=previous});
        }
    }
    if (snapshot.BaseRevision is { } expected && expected != currentRevision) return Results.Conflict(new { message = "Опубликованная версия изменилась после предпросмотра." });
    await using var save=new NpgsqlCommand("INSERT INTO public_snapshot(singleton,revision,checksum,payload) VALUES(true,$1,$2,$3) ON CONFLICT(singleton) DO UPDATE SET revision=excluded.revision,checksum=excluded.checksum,payload=excluded.payload,published_at=now()",connection,tx);
    save.Parameters.AddWithValue(snapshot.Revision);save.Parameters.AddWithValue(checksum);save.Parameters.AddWithValue(NpgsqlDbType.Jsonb,payload);
    await save.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
    return Results.Ok(new {revision=snapshot.Revision});
});
app.MapGet("/api/public/version",async (NpgsqlDataSource source,CancellationToken ct)=>
{
    await using var cmd=source.CreateCommand("SELECT revision,published_at FROM public_snapshot WHERE singleton=true");
    await using var reader=await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct)?Results.Ok(new {revision=reader.GetInt64(0),publishedAt=(DateTime?)reader.GetDateTime(1),timeZone="Europe/Moscow"}):Results.Ok(new {revision=0L,publishedAt=(DateTime?)null,timeZone="Europe/Moscow"});
});
app.MapGet("/api/public/groups",async (NpgsqlDataSource source,CancellationToken ct)=>
{
    var snapshot=await Snapshot(source,ct);
    if(snapshot is not null)return Results.Ok((snapshot.Groups ?? []).Concat(snapshot.Lessons.SelectMany(x => x.Participants?.Select(p => p.Group) ?? [x.Group])).Distinct().Order().ToArray());
    await using var cmd=source.CreateCommand("SELECT DISTINCT group_name FROM published_lessons ORDER BY group_name");
    await using var reader=await cmd.ExecuteReaderAsync(ct);var groups=new List<string>();
    while(await reader.ReadAsync(ct))groups.Add(reader.GetString(0));return Results.Ok(groups);
});
app.MapGet("/api/public/schedule",async Task<IResult> (string group,NpgsqlDataSource source,CancellationToken ct)=>
{
    if(string.IsNullOrWhiteSpace(group)||group.Length>150)return Results.BadRequest();
    var snapshot=await Snapshot(source,ct);
    if(snapshot is not null)return Results.Ok(snapshot.Lessons.Where(x=>x.Participants is not null ? x.Participants.Any(p => p.Group == group) : x.Group==group).OrderBy(x=>x.Date).ThenBy(x=>x.StartsAt).ThenBy(x=>x.Id).ToArray());
    await using var cmd=source.CreateCommand("SELECT id,group_name,day_label,starts_at,ends_at,subject,teacher,room FROM published_lessons WHERE group_name=$1 ORDER BY day_order,starts_at");cmd.Parameters.AddWithValue(group);
    await using var reader=await cmd.ExecuteReaderAsync(ct);var lessons=new List<PublicLesson>();
    while(await reader.ReadAsync(ct))lessons.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),""));
    return Results.Ok(lessons);
});
app.MapGet("/api/public/notice", async (NpgsqlDataSource source, CancellationToken ct) => Results.Ok(new { notice = (await Snapshot(source, ct))?.Notice }));
async Task<PublicLesson[]> AllLessons(NpgsqlDataSource source,CancellationToken ct)
{
    if(await Snapshot(source,ct) is { } snapshot) return snapshot.Lessons;
    await using var cmd=source.CreateCommand("SELECT id,group_name,day_label,starts_at,ends_at,subject,teacher,room FROM published_lessons ORDER BY day_order,starts_at");
    await using var reader=await cmd.ExecuteReaderAsync(ct);var lessons=new List<PublicLesson>();
    while(await reader.ReadAsync(ct)) lessons.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),""));
    return lessons.ToArray();
}
string[] Names(PublicLesson lesson,string kind) => kind switch {
    "groups" => lesson.Participants?.Select(p=>p.Group).ToArray() ?? [lesson.Group],
    "teachers" => [lesson.Teacher], "rooms" => [lesson.Room], _ => []
};
app.MapGet("/api/public/resources",async Task<IResult> (string kind,NpgsqlDataSource source,CancellationToken ct)=>
{
    if(kind is not ("groups" or "teachers" or "rooms")) return Results.BadRequest();
    var snapshot=await Snapshot(source,ct);
    var lessons=snapshot?.Lessons ?? await AllLessons(source,ct);
    return Results.Ok(lessons.SelectMany(l=>Names(l,kind)).Concat(kind=="groups" ? snapshot?.Groups ?? [] : []).Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct().Order().ToArray());
});
app.MapGet("/api/public/search",async Task<IResult> (HttpContext http,NpgsqlDataSource source,CancellationToken ct)=>
{
    var kind=http.Request.Query["kind"].ToString();var query=http.Request.Query["q"].ToString().Trim();
    var selected=http.Request.Query["resource"].Select(x=>x ?? "").ToHashSet(StringComparer.Ordinal);
    var from=http.Request.Query["from"].ToString();var to=http.Request.Query["to"].ToString();
    var pageText=http.Request.Query["page"].ToString();
    if(kind is not ("groups" or "teachers" or "rooms") || query.Length>200 || selected.Count>5000 || selected.Any(n=>n.Length>2000)
        || from!="" && !DateOnly.TryParseExact(from,"yyyy-MM-dd",out _) || to!="" && !DateOnly.TryParseExact(to,"yyyy-MM-dd",out _)
        || from!="" && to!="" && string.CompareOrdinal(from,to)>0
        || !int.TryParse(pageText=="" ? "1" : pageText,out var page) || page<1 || page>10000) return Results.BadRequest();
    var rows=(await AllLessons(source,ct)).Where(l=>(selected.Count==0 || Names(l,kind).Any(selected.Contains))
        && (from=="" || string.CompareOrdinal(l.Date,from)>=0) && (to=="" || string.CompareOrdinal(l.Date,to)<=0)
        && (query=="" || new[]{l.Subject,l.Teacher,l.Room}.Concat(Names(l,"groups")).Any(n=>n.Contains(query,StringComparison.OrdinalIgnoreCase))))
        .OrderBy(l=>l.Date).ThenBy(l=>l.StartsAt).ThenBy(l=>l.Id).ToArray();
    return Results.Ok(new {total=rows.Length,page,pageSize=50,lessons=rows.Skip((page-1)*50).Take(50)});
});
app.Run();
