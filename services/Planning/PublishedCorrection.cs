using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record PublishedMove(long Revision, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt);
sealed class PublishedCorrection(NpgsqlDataSource source, PublishedClient published, CatalogClient catalog, PlanningStore planning)
{
    public async Task<IResult> Move(int id, PublishedMove input, bool preview, HttpContext http, CancellationToken ct)
    {
        if (id<=0 || input.Revision<=0 || input.Date.Year is <2000 or >2100 || input.StartsAt>=input.EndsAt ||
            input.StartsAt.Ticks%TimeSpan.TicksPerMinute!=0 || input.EndsAt.Ticks%TimeSpan.TicksPerMinute!=0)
            return Results.BadRequest(new { message="Выберите дату и время: начало должно быть раньше окончания." });
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection,tx,ct);
        var current=await published.Read(ct);
        if (current.Revision!=input.Revision) return Results.Conflict(new { message="Расписание изменилось. Обновите список и снова выберите пару." });
        var index=Array.FindIndex(current.Lessons,l=>l.Id==id);
        if(index<0) return Results.NotFound(new { message="Пара не найдена в опубликованном расписании." });
        var before=current.Lessons[index];
        if(before.ReplacementStatus=="cancelled") return Results.Conflict(new { message="Отменённую пару нельзя перенести." });
        var date=input.Date.ToString("yyyy-MM-dd");
        var starts=input.StartsAt.ToString("HH:mm");
        var ends=input.EndsAt.ToString("HH:mm");
        if(before.Date==date && before.StartsAt==starts && before.EndsAt==ends)
            return Results.BadRequest(new { message="Дата и время не изменились." });
        var moved=before with { Date=date, Day=before.Date==date ? before.Day : before.Day==before.Date ? date : input.Date.ToString("dd.MM.yyyy"),
            StartsAt=starts, EndsAt=ends, PairNumber=before.StartsAt==starts && before.EndsAt==ends ? before.PairNumber : null,
            WeekType=before.Date==date ? before.WeekType : null };
        var data=await catalog.ReadAsync(http,ct);
        var model=new ScheduleOccupancy(data);
        var candidate=model.Published("опубликованное расписание",moved);
        var used=current.Lessons.Where(l=>l.Id!=id && l.Date==date && l.ReplacementStatus!="cancelled")
            .Select(l=>model.Published("опубликованное расписание",l));
        var conflict=ScheduleOccupancy.Validate(candidate,null,used);
        if(conflict.Error is {} error) return Results.Conflict(new { message=error });
        var blocks=await UnavailabilityStore.Read(connection,tx,ct,input.Date);
        if (PublishedBlock(before,data,input,blocks) is {} block)
            return Results.Conflict(new { message=block });
        if (preview) return Results.Ok(new { revision=current.Revision, warnings=conflict.Warnings });
        await using(var advance=new NpgsqlCommand("""
            SELECT setval(pg_get_serial_sequence('publications','revision'), GREATEST($1,last_value), true)
            FROM publications_revision_seq WHERE NOT is_called OR last_value < $1
            """,connection,tx))
        {
            advance.Parameters.AddWithValue(current.Revision);
            await advance.ExecuteNonQueryAsync(ct);
        }
        await using var create=new NpgsqlCommand("INSERT INTO publications(payload) VALUES ('{}'::jsonb) RETURNING revision",connection,tx);
        var revision=(long)(await create.ExecuteScalarAsync(ct))!;
        current.Lessons[index]=moved;
        var snapshot=current with { Revision=revision, BaseRevision=current.Revision, PublicationKind="single-correction" };
        await using(var save=new NpgsqlCommand("UPDATE publications SET payload=$1 WHERE revision=$2",connection,tx))
        {
            save.CommandTimeout=300;
            save.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.SerializeToUtf8Bytes(snapshot,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            save.Parameters.AddWithValue(revision);
            await save.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return await planning.Deliver(snapshot,ct);
    }

    private static string? PublishedBlock(PublicLesson lesson, Dictionary<string,CatalogItem[]> data, PublishedMove input,
        IEnumerable<UnavailabilityItem> blocks)
    {
        IEnumerable<int> Resource(string kind, int? id, string label) =>
            id is {} known ? [known] : data[kind].Where(x=>string.Equals(x.Name.Trim(),label.Trim(),StringComparison.OrdinalIgnoreCase)).Select(x=>x.Id);
        var groups=(lesson.Participants??[new(lesson.Group,0,lesson.GroupId)])
            .SelectMany(p=>Resource("groups",p.GroupId,p.Group).Select(id=>new WorkloadParticipant(id,p.Subgroup))).ToArray();
        var teachers=Resource("teachers",lesson.TeacherId,lesson.Teacher).ToHashSet();
        var rooms=Resource("rooms",lesson.RoomId,lesson.Room).ToHashSet();
        var groupRule=UnavailabilityStore.Conflict(new(0,0,0,0,input.Date,input.StartsAt,input.EndsAt),
            blocks.Where(b=>b.Input.Kind=="groups"),groups);
        if(groupRule is not null) return groupRule;
        foreach(var b in blocks.Where(b=>(b.Input.Kind=="teachers" && teachers.Contains(b.Input.ResourceId)) ||
            (b.Input.Kind=="rooms" && rooms.Contains(b.Input.ResourceId))))
            if(UnavailabilityStore.Conflict(new(0,b.Input.Kind=="teachers"?b.Input.ResourceId:0,0,b.Input.Kind=="rooms"?b.Input.ResourceId:0,
                input.Date,input.StartsAt,input.EndsAt),[b]) is {} error) return error;
        return null;
    }
}