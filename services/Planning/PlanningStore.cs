using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;
record SuggestionInput(int GroupId, int SubjectId, DateOnly Date, TimeSlot[] Slots, int[]? EquipmentIds);
sealed class PlanningStore(NpgsqlDataSource source,IHttpClientFactory clients,IConfiguration config,CatalogClient catalog,OccupancyReader occupancy,PublishedClient published)
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static string? Validate(LessonInput i)=>
        i.Date.Year<2000 || i.Date.Year>2100 || i.StartsAt>=i.EndsAt || i.StartsAt.Second!=0 || i.EndsAt.Second!=0 || i.StartsAt.Ticks%TimeSpan.TicksPerMinute!=0 || i.EndsAt.Ticks%TimeSpan.TicksPerMinute!=0
            ? "Укажите дату 2000–2100 и время в пределах одного дня, с точностью до минуты. Начало должно быть раньше окончания."
            : (i.EquipmentIds?.Length??0)>100 || (i.EquipmentIds??[]).Any(id=>id<=0) ? "Некорректное оборудование." : null;
    internal static async Task Lock(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(402001)",connection,tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    internal static async Task<List<DraftLesson>> Read(NpgsqlConnection connection,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT id,payload::text FROM lessons ORDER BY payload->>'date',payload->>'startsAt',id",connection,tx);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var result=new List<DraftLesson>();
        while(await reader.ReadAsync(ct)) result.Add(new(reader.GetInt32(0),JsonSerializer.Deserialize<LessonInput>(reader.GetString(1),Json)!));
        return result;
    }
    public async Task<List<DraftLesson>> List(CancellationToken ct)
    { await using var connection=await source.OpenConnectionAsync(ct);return await Read(connection,null,ct); }
    public async Task<IResult> Suggest(SuggestionInput request, HttpContext http, CancellationToken ct)
    {
        if (request.Date.Year is < 2000 or > 2100 || request.Slots is null || request.Slots.Length is < 1 or > 20 ||
            request.EquipmentIds is { Length: > 100 } || (request.EquipmentIds ?? []).Any(id => id <= 0))
            return Results.BadRequest(new { message = "Укажите дату, от 1 до 20 интервалов и корректные требования к оборудованию." });
        var intervals = new List<(TimeOnly Start, TimeOnly End)>();
        foreach (var slot in request.Slots)
        {
            if (slot is null || !TimeOnly.TryParseExact(slot.StartsAt, "HH:mm", out var start) ||
                !TimeOnly.TryParseExact(slot.EndsAt, "HH:mm", out var end) || start >= end)
                return Results.BadRequest(new { message = "Укажите интервалы HH:mm: начало раньше окончания." });
            if (!intervals.Contains((start, end))) intervals.Add((start, end));
        }
        var data = await catalog.ReadAsync(http, ct);
        if (!data["groups"].Any(x => x.Id == request.GroupId) || !data["subjects"].Any(x => x.Id == request.SubjectId) ||
            (request.EquipmentIds ?? []).Any(id => !data["equipment"].Any(x => x.Id == id)))
            return Results.BadRequest(new { message = "Группа, дисциплина или оборудование не найдены. Обновите справочники." });
        var teachers = data["teachers"].Where(x => x.SubjectIds.Contains(request.SubjectId)).OrderBy(x => x.Name).ThenBy(x => x.Id).ToArray();
        var rooms = data["rooms"].OrderBy(x => x.Name).ThenBy(x => x.Id).ToArray();
        if ((long)teachers.Length * rooms.Length * intervals.Count > 200000)
            return Results.BadRequest(new { message = "Слишком много сочетаний для полного поиска. Сократите число интервалов." });
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await Lock(connection, tx, ct);
        var occupied = await occupancy.Read(connection, tx, data, [request.Date.ToString("yyyy-MM-dd")], null, null, ct);
        var blocks = await UnavailabilityStore.Read(connection, tx, ct, request.Date);
        if ((long)teachers.Length * rooms.Length * intervals.Count * Math.Max(occupied.Length + blocks.Count, 1) > 5000000)
            return Results.BadRequest(new { message = "Слишком много сочетаний для полной проверки занятости. Сократите число интервалов." });
        var model = new ScheduleOccupancy(data);
        var options = new List<LessonInput>();
        var warnings = new HashSet<string>();
        var eligibleRooms = new HashSet<int>();
        foreach (var slot in intervals.OrderBy(x => x.Start))
            foreach (var teacher in teachers)
                foreach (var room in rooms)
                {
                    ct.ThrowIfCancellationRequested();
                    var candidate = new LessonInput(request.GroupId, teacher.Id, request.SubjectId, room.Id, request.Date, slot.Start, slot.End, request.EquipmentIds ?? []);
                    if (CatalogClient.Validate(candidate, data) is not null) continue;
                    eligibleRooms.Add(room.Id);
                    if (UnavailabilityStore.Conflict(candidate, blocks) is not null) continue;
                    var result = ScheduleOccupancy.Validate(model.Manual(new(0, candidate)), null, occupied);
                    if (result.Error is not null) continue;
                    warnings.UnionWith(result.Warnings);
                    if (options.Count < 50) options.Add(candidate);
                }
        await tx.CommitAsync(ct);
        return Results.Ok(new { options, warnings, qualifiedTeachers = teachers.Length, eligibleRooms = eligibleRooms.Count,
            notice = "Показано до 50 вариантов. Занятость, ограничения доступности и справочники повторно проверяются при сохранении. Нормативная нагрузка пока не учитывается." });
    }
    private static string? Conflicts(LessonInput input,IEnumerable<DraftLesson> lessons,int? except=null)
    {
        foreach(var lesson in lessons.Where(x=>x.Id!=except))
        {
            var other=lesson.Input;
            if(input.Date!=other.Date || input.StartsAt>=other.EndsAt || input.EndsAt<=other.StartsAt) continue;
            var reasons=new List<string>();
            if(input.GroupId==other.GroupId) reasons.Add("группа");
            if(input.TeacherId==other.TeacherId) reasons.Add("преподаватель");
            if(input.RoomId==other.RoomId) reasons.Add("аудитория");
            if(reasons.Count>0) return $"Пересечение с занятием №{lesson.Id}: {string.Join(", ",reasons)}.";
        }
        return null;
    }
    public async Task<IResult> Save(int? id,LessonInput input,HttpContext http,CancellationToken ct)
    {
        var error=Validate(input);if(error is not null)return Results.BadRequest(new {message=error});
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await Lock(connection,tx,ct);
        var lessons=await Read(connection,tx,ct);
        if(id is not null && !lessons.Any(x=>x.Id==id))return Results.NotFound();
        if(lessons.Count>=2000 && id is null)return Results.BadRequest(new {message="В одном черновике допустимо до 2000 занятий."});
        var data=await catalog.ReadAsync(http,ct);
        error=CatalogClient.Validate(input,data)??Conflicts(input,lessons,id);
        error ??= UnavailabilityStore.Conflict(input, await UnavailabilityStore.Read(connection, tx, ct, input.Date));
        if(error is not null)return Results.Conflict(new {message=error});
        var model=new ScheduleOccupancy(data);
        var old=lessons.SingleOrDefault(l=>l.Id==id);
        var checkedOccupancy=await occupancy.Check(connection,tx,data,model.Manual(new(id??0,input)),old is null?null:model.Manual(old),null,id,ct);
        if(checkedOccupancy.Error is {} conflict) return Results.Conflict(new {message=conflict});
        input=input with {EquipmentIds=(input.EquipmentIds??[]).Distinct().Order().ToArray()};
        await using var cmd=new NpgsqlCommand(id is null?"INSERT INTO lessons(payload) VALUES ($1) RETURNING id":"UPDATE lessons SET payload=$1 WHERE id=$2 RETURNING id",connection,tx);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(input,Json));
        if(id is not null)cmd.Parameters.AddWithValue(id.Value);
        var saved=(int)(await cmd.ExecuteScalarAsync(ct))!;
        await tx.CommitAsync(ct);
        return Results.Ok(new {id=saved,input,validationWarnings=checkedOccupancy.Warnings});
    }
    public async Task<IResult> Delete(int id,CancellationToken ct)
    {
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);await Lock(connection,tx,ct);
        await using var cmd=new NpgsqlCommand("DELETE FROM lessons WHERE id=$1",connection,tx);cmd.Parameters.AddWithValue(id);
        var count=await cmd.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
        return count==0?Results.NotFound():Results.NoContent();
    }
    public async Task<IResult> Publish(HttpContext http,CancellationToken ct)
    {
        ScheduleSnapshot snapshot;
        await using(var connection=await source.OpenConnectionAsync(ct))
        await using(var tx=await connection.BeginTransactionAsync(ct))
        {
            await Lock(connection,tx,ct);
            var lessons=await Read(connection,tx,ct);
            if(lessons.Count==0)
                return Results.Conflict(new { message="Черновик пуст. Опубликованное расписание не будет затронуто." });
            // Full replacement is compatible only with an earlier publication owned by this manual draft path.
            await using var known = new NpgsqlCommand("""
                SELECT revision FROM publications
                WHERE delivered AND payload->>'publicationKind'='manual-draft'
                ORDER BY revision DESC LIMIT 1
                """, connection, tx);
            var owned=await known.ExecuteScalarAsync(ct) as long?;
            long baseRevision;
            try { baseRevision=(await published.ReadDates([],ct)).Revision; }
            catch(HttpRequestException) when(owned is not null) { baseRevision=owned.Value; }
            if(baseRevision!=0 && baseRevision!=owned)
                return Results.Conflict(new { message="Уже есть опубликованное расписание из другого источника. Воспользуйтесь точечной правкой или публикацией выбранных занятий." });
            var data=await catalog.ReadAsync(http,ct);
            var blocks=await UnavailabilityStore.Read(connection,tx,ct);
            foreach(var lesson in lessons)
            {
                var error=CatalogClient.Validate(lesson.Input,data)??Conflicts(lesson.Input,lessons,lesson.Id)??UnavailabilityStore.Conflict(lesson.Input,blocks);
                if(error is not null)return Results.Conflict(new {message=$"Занятие №{lesson.Id}: {error}"});
            }
            // Freeze the entire snapshot before delivery; sequence ids are never reused after rollback.
            await using var create=new NpgsqlCommand("INSERT INTO publications(payload) VALUES ('{}'::jsonb) RETURNING revision",connection,tx);
            var revision=(long)(await create.ExecuteScalarAsync(ct))!;
            snapshot=new(revision,"Europe/Moscow",lessons.Select(x=>CatalogClient.Public(x,data)).ToArray(),BaseRevision:baseRevision,PublicationKind:"manual-draft");
            await using var save=new NpgsqlCommand("UPDATE publications SET payload=$1 WHERE revision=$2",connection,tx);
            save.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(snapshot,Json));save.Parameters.AddWithValue(revision);
            await save.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
        }
        return await Deliver(snapshot,ct);
    }
    public async Task<IResult> Retry(long revision,CancellationToken ct)
    {
        await using var cmd=source.CreateCommand("SELECT payload::text FROM publications WHERE revision=$1");cmd.Parameters.AddWithValue(revision);
        var json=await cmd.ExecuteScalarAsync(ct);
        if(json is not string value) return Results.NotFound();
        var snapshot=JsonSerializer.Deserialize<ScheduleSnapshot>(value,Json)!;
        if(snapshot.BaseRevision is null && (await published.ReadDates([],ct)).Revision!=snapshot.Revision)
            return Results.Conflict(new { message="Старая публикация не содержит исходной версии. Повторная доставка заблокирована." });
        return await Deliver(snapshot,ct);
    }
    public async Task<object> Publications(CancellationToken ct)
    {
        await using var cmd=source.CreateCommand("SELECT revision,delivered,created_at FROM publications ORDER BY revision DESC LIMIT 20");
        await using var reader=await cmd.ExecuteReaderAsync(ct);var rows=new List<object>();
        while(await reader.ReadAsync(ct))rows.Add(new {revision=reader.GetInt64(0),delivered=reader.GetBoolean(1),createdAt=reader.GetDateTime(2)});
        return rows;
    }
    internal async Task<IResult> Deliver(ScheduleSnapshot snapshot,CancellationToken ct)
    {
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Put,"api/internal/snapshot");
            request.Headers.Add("X-Publish-Key",config["Publication:Key"]);
            request.Content=JsonContent.Create(snapshot);
            using var response=await clients.CreateClient("published").SendAsync(request,ct);
            if(response.StatusCode==System.Net.HttpStatusCode.Conflict)return Results.Conflict(new {message="Версия устарела: опубликована более новая версия. Обновите список публикаций.",revision=snapshot.Revision});
            response.EnsureSuccessStatusCode();
            await using var cmd=source.CreateCommand("UPDATE publications SET delivered=true WHERE revision=$1");cmd.Parameters.AddWithValue(snapshot.Revision);await cmd.ExecuteNonQueryAsync(ct);
            return Results.Ok(new {revision=snapshot.Revision,message="Расписание опубликовано."});
        }
        catch(Exception ex) when(ex is HttpRequestException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {return Results.Json(new {message=$"Версия №{snapshot.Revision} сохранена, но доставка не подтверждена. Повторите доставку в списке публикаций.",revision=snapshot.Revision},statusCode:503);}
    }
}
