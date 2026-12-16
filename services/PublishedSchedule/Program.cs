using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;
var builder=WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = PublicScheduleLimits.MaxSnapshotBytes);
builder.Services.AddProblemDetails();builder.AddDatabase();
var key=builder.Configuration["Publication:Key"]??"";
if(key.Length<32)throw new InvalidOperationException("Publication__Key must contain at least 32 characters.");
var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
// Acquire before deserializing. Concurrent large uploads must not allocate multiple object graphs.
var publicationIngress = new SemaphoreSlim(1, 1);
var app=builder.Build();app.UseExceptionHandler();app.MapDatabaseHealth();
await app.MigrateAsync(typeof(Program).Assembly);
async Task<ScheduleSnapshot?> Snapshot(NpgsqlDataSource source,CancellationToken ct)
{
    await using var cmd=source.CreateCommand("SELECT payload::text FROM public_snapshot WHERE singleton=true");
    return await cmd.ExecuteScalarAsync(ct) is string value?JsonSerializer.Deserialize<ScheduleSnapshot>(value,json):null;
}
bool Authorized(HttpContext http) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers["X-Publish-Key"].ToString())), SHA256.HashData(Encoding.UTF8.GetBytes(key)));
app.MapGet("/api/internal/snapshot", async (HttpContext http, NpgsqlDataSource source, CancellationToken ct) =>
{
    if (!Authorized(http)) { http.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    await using var cmd = source.CreateCommand("SELECT convert_to(payload::text,'UTF8') FROM public_snapshot WHERE singleton=true");
    await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
    if (!await reader.ReadAsync(ct))
    {
        await http.Response.WriteAsJsonAsync(new ScheduleSnapshot(0, "Europe/Moscow", []), ct);
        return;
    }
    // Write the stored JSON to HTTP in chunks, without rebuilding a second in-memory object graph.
    http.Response.ContentType = "application/json; charset=utf-8";
    await using var content = reader.GetStream(0);
    await content.CopyToAsync(http.Response.Body, ct);
});
app.MapPost("/api/internal/occupancy",async Task<IResult> (string[] dates,int? includeLessonId,HttpContext http,NpgsqlDataSource source,CancellationToken ct)=>
{
    if(!Authorized(http))return Results.Unauthorized();
    if(includeLessonId is <=0 || dates is null || dates.Any(d=>d is null || !DateOnly.TryParseExact(d,"yyyy-MM-dd",out _)))return Results.BadRequest();
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
    await using var version=new NpgsqlCommand("SELECT revision FROM public_snapshot WHERE singleton=true",connection,tx);
    var value=await version.ExecuteScalarAsync(ct);
    var revision=value is long current ? current : 0;
    var lessons=new List<PublicLesson>();
    if(revision>0 && (dates.Length>0 || includeLessonId.HasValue))
    {
        const string sql="SELECT payload::text FROM public_search_lessons WHERE date_value=ANY($1)";
        await using var query=new NpgsqlCommand(includeLessonId.HasValue ? sql+" OR id=$2" : sql,connection,tx);
        query.Parameters.AddWithValue(dates.Distinct().ToArray());
        if(includeLessonId is int id)query.Parameters.AddWithValue(id);
        await using var reader=await query.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))lessons.Add(JsonSerializer.Deserialize<PublicLesson>(reader.GetString(0),json)!);
    }
    if(includeLessonId.HasValue)http.Response.Headers["X-Included-Lesson"]="1";
    return Results.Ok(new ScheduleSnapshot(revision,"Europe/Moscow",lessons.ToArray()));
});
app.MapPut("/api/internal/snapshot",async Task<IResult> (HttpContext http,NpgsqlDataSource source,CancellationToken ct)=>
{
    if (!Authorized(http)) return Results.Unauthorized();
    if (!http.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    // Do not queue large bodies in this process. The caller can retry the same revision.
    if (!await publicationIngress.WaitAsync(0, ct))
    {
        http.Response.Headers.RetryAfter = "3";
        return Results.Json(new { message = "Выполняется другая публикация. Повторите попытку." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    try
    {
        ScheduleSnapshot? snapshot;
        try { snapshot = await http.Request.ReadFromJsonAsync<ScheduleSnapshot>(json, ct); }
        catch (JsonException) { return Results.BadRequest(new { message = "Недопустимый JSON снимка." }); }
        if(snapshot is null || snapshot.Revision<=0 || snapshot.TimeZone!="Europe/Moscow" || snapshot.Lessons is null || snapshot.Lessons.Length>PublicScheduleLimits.MaxLessons || snapshot.Lessons.Any(x => x is null) || snapshot.Lessons.Select(x=>x.Id).Distinct().Count()!=snapshot.Lessons.Length)return Results.BadRequest();
        if (snapshot.Groups is not null && (snapshot.Groups.Length > 5000 || snapshot.Groups.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 150))) return Results.BadRequest();
        var cancelled = snapshot.CancelledLessons ?? [];
        if(cancelled.Any(x => x is null) || cancelled.Length > PublicScheduleLimits.MaxLessons ||
            snapshot.Lessons.Concat(cancelled).Select(x => x.Id).Distinct().Count() != snapshot.Lessons.Length + cancelled.Length ||
            snapshot.ProtectedOrigins?.Any(string.IsNullOrWhiteSpace) == true) return Results.BadRequest();
        foreach(var lesson in snapshot.Lessons.Concat(cancelled))
            if(lesson.Id<=0 || lesson.TeacherId is <=0 || lesson.RoomId is <=0 || lesson.GroupId is <=0 || lesson.Participants?.Any(p=>p?.GroupId is <=0)==true || string.IsNullOrWhiteSpace(lesson.Group) || lesson.Group.Length > 150 || new[]{lesson.Day,lesson.Subject,lesson.Teacher,lesson.Room}.Any(x=>x is null||x.Length>2000)
                || lesson.Participants is null && new[]{lesson.Day,lesson.Subject,lesson.Teacher,lesson.Room}.Any(x=>string.IsNullOrWhiteSpace(x)||x.Length>150)
                || lesson.Participants is not null && (lesson.Participants.Length is < 1 or > 500 || lesson.Participants.Any(p => p is null || string.IsNullOrWhiteSpace(p.Group) || p.Group.Length > 150 || p.Subgroup < 0))
                || lesson.MovedFrom is {} previous &&
                    (!DateOnly.TryParseExact(previous.Date,"yyyy-MM-dd",out var priorDate) || priorDate.Year is <2000 or >2100
                     || !TimeOnly.TryParseExact(previous.StartsAt,"HH:mm",out var priorStart)
                     || !TimeOnly.TryParseExact(previous.EndsAt,"HH:mm",out var priorEnd) || priorStart>=priorEnd)
                || !DateOnly.TryParseExact(lesson.Date,"yyyy-MM-dd",out var date) || date.Year<2000 || date.Year>2100
                || !TimeOnly.TryParseExact(lesson.StartsAt,"HH:mm",out var start) || !TimeOnly.TryParseExact(lesson.EndsAt,"HH:mm",out var end) || start>=end)return Results.BadRequest();
        var revision = snapshot.Revision;
        var baseRevision = snapshot.BaseRevision;
        var notice = snapshot.Notice;
        // Keep the canonical checksum and exact JSON shape; spool the serialized bytes instead of
        // retaining a second giant array in the .NET heap. Dispose/delete on success, error or cancellation.
        var filename = Path.Combine(Path.GetTempPath(), $"studyflow-snapshot-{Guid.NewGuid():N}.json");
        await using var payload = new FileStream(filename, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        await JsonSerializer.SerializeAsync(payload, snapshot, json, ct);
        payload.Position = 0;
        var checksum = Convert.ToHexString(await SHA256.HashDataAsync(payload, ct));
        payload.Position = 0;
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
                if(revision<previous || revision==previous && reader.GetString(1)!=checksum)return Results.Conflict();
                if(revision==previous)return Results.Ok(new {revision=previous});
            }
        }
        if (baseRevision is { } expected && expected != currentRevision) return Results.Conflict(new { message = "Опубликованная версия изменилась после предпросмотра." });
        // Avoid expanding the entire stored JSON inside PostgreSQL a second time. Stream the rows
        // into a transaction-local table instead; an aborted COPY never becomes visible to readers.
        await using (var stage = new NpgsqlCommand(
            "CREATE TEMP TABLE incoming_public_lessons (id integer NOT NULL, payload jsonb NOT NULL) ON COMMIT DROP", connection, tx))
            await stage.ExecuteNonQueryAsync(ct);
        await using (var rows = await connection.BeginBinaryImportAsync(
            "COPY pg_temp.incoming_public_lessons (id, payload) FROM STDIN (FORMAT BINARY)", ct))
        {
            rows.Timeout = TimeSpan.FromMinutes(5);
            foreach (var lesson in snapshot.Lessons)
            {
                await rows.StartRowAsync(ct);
                await rows.WriteAsync(lesson.Id, NpgsqlDbType.Integer, ct);
                await rows.WriteAsync(JsonSerializer.Serialize(lesson, json), NpgsqlDbType.Jsonb, ct);
            }
            await rows.CompleteAsync(ct);
        }
        var groups = snapshot.Groups ?? [];
        snapshot = null;
        await using var save=new NpgsqlCommand("INSERT INTO public_snapshot(singleton,revision,checksum,payload,notice,notice_revision) VALUES(true,$1,$2,$3,$4,$1) ON CONFLICT(singleton) DO UPDATE SET revision=excluded.revision,checksum=excluded.checksum,payload=excluded.payload,notice=excluded.notice,notice_revision=excluded.notice_revision,published_at=now()",connection,tx);
        save.CommandTimeout=300;
        save.Parameters.AddWithValue(revision);save.Parameters.AddWithValue(checksum);save.Parameters.AddWithValue(NpgsqlDbType.Json,payload);
        save.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)notice ?? DBNull.Value);
        await save.ExecuteNonQueryAsync(ct);
        // Снимок и его поисковый индекс всегда переключаются в одной транзакции.
        await using(var projection = new NpgsqlCommand("SELECT apply_staged_public_search_projection($1)", connection, tx))
        {
            projection.CommandTimeout = 300;
            projection.Parameters.AddWithValue(groups);
            await projection.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new {revision});
    }
    finally { publicationIngress.Release(); }
});
app.MapGet("/api/public/schedule.ics", GroupCalendar.Get);
app.MapGet("/api/public/version",async (NpgsqlDataSource source,CancellationToken ct)=>
{
    await using var cmd=source.CreateCommand("SELECT revision,published_at FROM public_snapshot WHERE singleton=true");
    await using var reader=await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct)?Results.Ok(new {revision=reader.GetInt64(0),publishedAt=(DateTime?)reader.GetDateTime(1),timeZone="Europe/Moscow"}):Results.Ok(new {revision=0L,publishedAt=(DateTime?)null,timeZone="Europe/Moscow"});
});
app.MapGet("/api/public/groups",async (NpgsqlDataSource source,CancellationToken ct)=>
{
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
    await using var present=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM public_snapshot WHERE singleton=true)",connection,tx);
    var hasSnapshot=(bool)(await present.ExecuteScalarAsync(ct))!;
    await using var cmd=new NpgsqlCommand(hasSnapshot?"SELECT name FROM public_search_groups ORDER BY name":"SELECT DISTINCT group_name FROM published_lessons ORDER BY group_name",connection,tx);
    await using var reader=await cmd.ExecuteReaderAsync(ct);var groups=new List<string>();
    while(await reader.ReadAsync(ct))groups.Add(reader.GetString(0));return Results.Ok(groups);
});
app.MapGet("/api/public/schedule",async Task<IResult> (string group,NpgsqlDataSource source,CancellationToken ct)=>
{
    if(string.IsNullOrWhiteSpace(group)||group.Length>150)return Results.BadRequest();
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
    await using var present=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM public_snapshot WHERE singleton=true)",connection,tx);
    var hasSnapshot=(bool)(await present.ExecuteScalarAsync(ct))!;
    if(hasSnapshot)
    {
        await using var indexed=new NpgsqlCommand("SELECT l.payload::text FROM public_search_resources r JOIN public_search_lessons l ON l.id=r.lesson_id WHERE r.kind='groups' AND r.name=$1 ORDER BY l.date_value,l.starts_at,l.id",connection,tx);
        indexed.Parameters.AddWithValue(group);
        await using var rows=await indexed.ExecuteReaderAsync(ct);var found=new List<PublicLesson>();
        while(await rows.ReadAsync(ct))found.Add(JsonSerializer.Deserialize<PublicLesson>(rows.GetString(0),json)!);
        return Results.Ok(found);
    }
    await using var cmd=new NpgsqlCommand("SELECT id,group_name,day_label,starts_at,ends_at,subject,teacher,room FROM published_lessons WHERE group_name=$1 ORDER BY day_order,starts_at",connection,tx);cmd.Parameters.AddWithValue(group);
    await using var reader=await cmd.ExecuteReaderAsync(ct);var lessons=new List<PublicLesson>();
    while(await reader.ReadAsync(ct))lessons.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),""));
    return Results.Ok(lessons);
});
app.MapGet("/api/public/notice", async (NpgsqlDataSource source, CancellationToken ct) => {
    await using var cmd=source.CreateCommand("SELECT CASE WHEN notice_revision=revision THEN notice ELSE payload->>'notice' END FROM public_snapshot WHERE singleton=true");
    await using var reader=await cmd.ExecuteReaderAsync(ct);
    if(!await reader.ReadAsync(ct))
        return Results.Ok(new { notice = "Это демонстрационное расписание. Настоящие занятия появятся после первой публикации." });
    return Results.Ok(new { notice = reader.IsDBNull(0) ? null : reader.GetString(0) });
});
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
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
    await using var present=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM public_snapshot WHERE singleton=true)",connection,tx);
    if((bool)(await present.ExecuteScalarAsync(ct))!)
    {
        var sql=kind=="groups"?"SELECT name FROM public_search_groups ORDER BY name":"SELECT DISTINCT name FROM public_search_resources WHERE kind=$1 AND name !~ '^[[:space:]]*$' ORDER BY name";
        await using var query=new NpgsqlCommand(sql,connection,tx);
        if(kind!="groups")query.Parameters.AddWithValue(kind);
        await using var reader=await query.ExecuteReaderAsync(ct);var names=new List<string>();
        while(await reader.ReadAsync(ct))names.Add(reader.GetString(0));
        return Results.Ok(names);
    }
    var lessons=await AllLessons(source,ct);
    return Results.Ok(lessons.SelectMany(l=>Names(l,kind)).Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct().Order().ToArray());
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
    await using var connection=await source.OpenConnectionAsync(ct);
    await using var tx=await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
    await using var present=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM public_snapshot WHERE singleton=true)",connection,tx);
    if((bool)(await present.ExecuteScalarAsync(ct))!)
    {
        const string scope="""
            FROM public_search_lessons l WHERE ($1='' OR l.date_value >= $1) AND ($2='' OR l.date_value <= $2)
            AND (cardinality($3::text[])=0 OR EXISTS(SELECT 1 FROM public_search_resources r WHERE r.lesson_id=l.id AND r.kind=$4 AND r.name=ANY($3)))
            """;
        const string exact="""
            AND (strpos(public_search_fold(l.subject),public_search_fold($5))>0 OR strpos(public_search_fold(l.teacher),public_search_fold($5))>0 OR strpos(public_search_fold(l.room),public_search_fold($5))>0
                OR EXISTS(SELECT 1 FROM unnest(l.group_names) AS g(name) WHERE strpos(public_search_fold(g.name),public_search_fold($5))>0))
            """;
        const string indexedMatch="""
            AND public_search_fields(l.subject,l.teacher,l.room,l.group_names)
                LIKE ('%' || replace(replace(replace(public_search_fold($5),'!','!!'),'%','!%'),'_','!_') || '%') ESCAPE '!'
            """;
        const string shortMatch="""
            AND strpos(public_search_fields(l.subject,l.teacher,l.room,l.group_names),public_search_fold($5))>0
            """;
        var withQuery = query.Length != 0;
        var boundedDates = from.Length != 0 && to.Length != 0 &&
            DateOnly.ParseExact(to,"yyyy-MM-dd").DayNumber - DateOnly.ParseExact(from,"yyyy-MM-dd").DayNumber <= 92;
        // A short time window can use the existing date index without a second
        // trigram scan. Keep the Unicode-aware per-field match on this path.
        var filter = boundedDates ? exact : query.EnumerateRunes().Count() >= 3 ? indexedMatch : shortMatch;
        // The newline separator can only participate in a false cross-field match
        // when the query itself includes a newline. Validate those queries per field.
        var where = scope + (withQuery ? " " + filter : "") + (!boundedDates && query.Contains('\n') ? " " + exact : "");
        var offsetParameter = withQuery ? "$6" : "$5";
        void Filters(NpgsqlCommand command)
        {
            command.Parameters.AddWithValue(from);command.Parameters.AddWithValue(to);
            command.Parameters.AddWithValue(NpgsqlDbType.Array|NpgsqlDbType.Text,selected.ToArray());
            command.Parameters.AddWithValue(kind);
            if (withQuery) command.Parameters.AddWithValue(query);
        }
        await using var count=new NpgsqlCommand($"SELECT count(*) {where}",connection,tx);
        Filters(count);var total=(long)(await count.ExecuteScalarAsync(ct))!;
        await using var indexed=new NpgsqlCommand($"SELECT l.payload::text {where} ORDER BY l.date_value,l.starts_at,l.id OFFSET {offsetParameter} LIMIT 50",connection,tx);
        Filters(indexed);indexed.Parameters.AddWithValue((page-1)*50);
        await using var reader=await indexed.ExecuteReaderAsync(ct);var found=new List<PublicLesson>();
        while(await reader.ReadAsync(ct))found.Add(JsonSerializer.Deserialize<PublicLesson>(reader.GetString(0),json)!);
        return Results.Ok(new {total,page,pageSize=50,lessons=found});
    }
    var rows=(await AllLessons(source,ct)).Where(l=>(selected.Count==0 || Names(l,kind).Any(selected.Contains))
        && (from=="" || string.CompareOrdinal(l.Date,from)>=0) && (to=="" || string.CompareOrdinal(l.Date,to)<=0)
        && (query=="" || new[]{l.Subject,l.Teacher,l.Room}.Concat(Names(l,"groups")).Any(n=>n.Contains(query,StringComparison.OrdinalIgnoreCase))))
        .OrderBy(l=>l.Date).ThenBy(l=>l.StartsAt).ThenBy(l=>l.Id).ToArray();
    return Results.Ok(new {total=rows.Length,page,pageSize=50,lessons=rows.Skip((page-1)*50).Take(50)});
});
app.Run();
