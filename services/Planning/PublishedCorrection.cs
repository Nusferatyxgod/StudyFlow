using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record PublishedMove(long Revision, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt);
record PublishedChange(long Revision, string Operation, int? LessonId, int? OtherLessonId, LessonInput? Lesson, bool AllowUnknownCapacity=false);
sealed class PublishedCorrection(NpgsqlDataSource source, PublishedClient published, CatalogClient catalog, PlanningStore planning)
{
    public async Task<IResult> Lessons(string group, string date, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(group) || group.Length > 150 || !DateOnly.TryParseExact(date, "yyyy-MM-dd", out _))
            return Results.BadRequest(new { message = "Выберите группу и дату." });
        var current = await published.Read(ct);
        bool Matches(PublicLesson lesson) => lesson.Date == date &&
            (lesson.Participants?.Any(p => p.Group == group) ?? lesson.Group == group);
        return Results.Ok(new { revision = current.Revision,
            rows = current.Lessons.Where(l => Matches(l) && l.ReplacementStatus != "cancelled").ToArray(),
            cancelled = (current.CancelledLessons ?? []).Where(Matches).ToArray() });
    }

    public async Task<IResult> Move(int id, PublishedMove input, bool preview, HttpContext http, CancellationToken ct)
    {
        if (id<=0 || input.Revision<=0 || input.Date.Year is <2000 or >2100 || input.StartsAt>=input.EndsAt ||
            input.StartsAt.Ticks%TimeSpan.TicksPerMinute!=0 || input.EndsAt.Ticks%TimeSpan.TicksPerMinute!=0)
            return Results.BadRequest(new { message="Выберите дату и время: начало должно быть раньше окончания." });
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection,tx,ct);
        var current=await published.Read(ct,connection,tx);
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
        var moved=WithSlot(before,date,starts,ends);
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
        current.Lessons[index]=moved;
        return await Publish(connection,tx,current,current.Lessons,[moved],ct);
    }

    public async Task<IResult> Change(PublishedChange change, bool preview, HttpContext http, CancellationToken ct)
    {
        if(change.Revision<=0 || change.Operation is not ("add" or "remove" or "swap" or "restore"))
            return Results.BadRequest(new { message="Выберите действие и обновите расписание." });
        await using var connection=await source.OpenConnectionAsync(ct);
        await using var tx=await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection,tx,ct);
        var current=await published.Read(ct,connection,tx);
        if(current.Revision!=change.Revision)
            return Results.Conflict(new { message="Расписание изменилось. Обновите список и проверьте изменение ещё раз." });
        var lessonId=change.LessonId.GetValueOrDefault();
        var index=Array.FindIndex(current.Lessons,l=>l.Id==lessonId);
        if(change.Operation is not ("add" or "restore") && (lessonId<=0 || index<0))
            return Results.NotFound(new { message="Пара не найдена в опубликованном расписании." });
        var warnings=new HashSet<string>();
        var replaced=new HashSet<int>();
        var candidates=new List<PublicLesson>();
        var cancelled=current.CancelledLessons ?? [];
        int otherIndex=-1;
        Dictionary<string,CatalogItem[]>? data=null;
        if(change.Operation=="add")
        {
            if(change.Lesson is not {} input || PlanningStore.Validate(input) is {} || change.LessonId is not null || change.OtherLessonId is not null)
                return Results.BadRequest(new { message="Заполните группу, преподавателя, дисциплину, аудиторию и корректное время." });
            if(current.Lessons.Length>=PublicScheduleLimits.MaxLessons)
                return Results.Conflict(new { message="Достигнут предел количества опубликованных пар." });
            data=await catalog.ReadAsync(http,ct);
            if(CatalogClient.Validate(input,data,change.AllowUnknownCapacity) is {} error)
                return Results.Conflict(new { message=error });
            if(change.AllowUnknownCapacity && (data["rooms"].Single(r=>r.Id==input.RoomId).Capacity is null ||
               data["groups"].Single(g=>g.Id==input.GroupId).StudentCount is null))
                warnings.Add("Вместимость или численность не указана в справочниках. Места подтверждены диспетчером вручную для этой пары. Справочники не изменились.");
            var max=current.Lessons.Concat(cancelled).Select(x=>x.Id).DefaultIfEmpty(0).Max();
            if(max==int.MaxValue) return Results.Conflict(new { message="Не удалось выделить номер для новой пары." });
            candidates.Add(CatalogClient.Public(new(max+1,input),data) with { OriginKey="live:"+Guid.NewGuid().ToString("N") });
        }
        else if(change.Operation=="restore")
        {
            if(change.Lesson is not null || change.OtherLessonId is not null)
                return Results.BadRequest(new { message="Выберите одну отменённую пару." });
            var saved=cancelled.FirstOrDefault(l=>l.Id==lessonId);
            if(saved is null) return Results.NotFound(new { message="Отменённая пара не найдена. Обновите список." });
            if(index>=0 || saved.OriginKey is not null && current.Lessons.Any(l=>l.OriginKey==saved.OriginKey))
                return Results.Conflict(new { message="Эта пара уже есть в расписании. Обновите список." });
            if(current.Lessons.Length>=PublicScheduleLimits.MaxLessons)
                return Results.Conflict(new { message="Достигнут предел количества опубликованных пар." });
            candidates.Add(saved);
            data=await catalog.ReadAsync(http,ct);
        }
        else if(change.Operation=="swap")
        {
            var otherId=change.OtherLessonId.GetValueOrDefault();
            if(otherId<=0 || otherId==lessonId || change.Lesson is not null)
                return Results.BadRequest(new { message="Выберите две разные пары." });
            otherIndex=Array.FindIndex(current.Lessons,l=>l.Id==otherId);
            if(otherIndex<0) return Results.NotFound(new { message="Вторая пара не найдена." });
            var first=current.Lessons[index];
            var second=current.Lessons[otherIndex];
            if(first.ReplacementStatus=="cancelled" || second.ReplacementStatus=="cancelled")
                return Results.Conflict(new { message="Отменённые пары нельзя поменять местами." });
            if((first.Date,first.StartsAt,first.EndsAt)==(second.Date,second.StartsAt,second.EndsAt))
                return Results.BadRequest(new { message="У этих пар одинаковое время; обмен ничего не изменит." });
            replaced.UnionWith([first.Id,second.Id]);
            candidates.Add(WithSlot(first,second.Date,second.StartsAt,second.EndsAt));
            candidates.Add(WithSlot(second,first.Date,first.StartsAt,first.EndsAt));
            data=await catalog.ReadAsync(http,ct);
        }
        else
        {
            if(change.OtherLessonId is not null || change.Lesson is not null)
                return Results.BadRequest(new { message="Удаление принимает только одну выбранную пару." });
            warnings.Add("Эта пара исчезнет у студентов. Другие пары останутся без изменений.");
            warnings.Add("Отменённую пару можно будет найти по этой группе и дате и восстановить после проверки.");
        }
        if(data is not null)
        {
            var model=new ScheduleOccupancy(data);
            var dates=candidates.Select(x=>x.Date).ToHashSet(StringComparer.Ordinal);
            var occupied=current.Lessons.Where(l=>dates.Contains(l.Date) && !replaced.Contains(l.Id) && l.ReplacementStatus!="cancelled")
                .Select(l=>model.Published("опубликованное расписание",l)).ToList();
            foreach(var pair in candidates)
            {
                var lesson=model.Published("выбранные изменения",pair);
                var result=ScheduleOccupancy.Validate(lesson,null,occupied);
                if(result.Error is {} conflict) return Results.Conflict(new { message=conflict });
                warnings.UnionWith(result.Warnings);
                var slot=new PublishedMove(current.Revision,DateOnly.ParseExact(pair.Date,"yyyy-MM-dd"),
                    TimeOnly.ParseExact(pair.StartsAt,"HH:mm"),TimeOnly.ParseExact(pair.EndsAt,"HH:mm"));
                var blocks=await UnavailabilityStore.Read(connection,tx,ct,slot.Date);
                if(PublishedBlock(pair,data,slot,blocks) is {} unavailable)
                    return Results.Conflict(new { message=unavailable });
                occupied.Add(lesson);
            }
        }
        if(preview) return Results.Ok(new { revision=current.Revision,warnings=warnings.ToArray() });
        var lessons=current.Lessons;
        switch(change.Operation)
        {
            case "add":
                lessons=[.. lessons,candidates[0]];
                break;
            case "remove":
                cancelled=[.. cancelled,current.Lessons[index]];
                lessons=lessons.Where(l=>l.Id!=lessonId).ToArray();
                break;
            case "restore":
                lessons=[.. lessons,candidates[0]];
                cancelled=cancelled.Where(l=>l.Id!=lessonId).ToArray();
                break;
            case "swap":
                lessons[index]=candidates[0];
                lessons[otherIndex]=candidates[1];
                break;
        }
        var edited=change.Operation=="remove" ? new[] { current.Lessons[index] } : candidates.ToArray();
        return await Publish(connection,tx,current with { CancelledLessons=cancelled },lessons,edited,ct);
    }

    private static PublicLesson WithSlot(PublicLesson pair,string date,string starts,string ends) =>
        pair with { Date=date, Day=pair.Date==date ? pair.Day : pair.Day==pair.Date ? date : DateOnly.ParseExact(date,"yyyy-MM-dd").ToString("dd.MM.yyyy"),
            StartsAt=starts, EndsAt=ends, PairNumber=pair.Date==date && pair.StartsAt==starts && pair.EndsAt==ends ? pair.PairNumber : null,
            WeekType=pair.Date==date ? pair.WeekType : null };

    private async Task<IResult> Publish(NpgsqlConnection connection,NpgsqlTransaction tx,ScheduleSnapshot current,PublicLesson[] lessons,PublicLesson[] edited,CancellationToken ct)
    {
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

        var protectedOrigins=(current.ProtectedOrigins ?? []).Concat(edited.Select(l=>l.OriginKey).OfType<string>()
            .Where(key=>!string.IsNullOrWhiteSpace(key))).Distinct(StringComparer.Ordinal).ToArray();
        var snapshot=current with { Revision=revision, BaseRevision=current.Revision, Lessons=lessons, PublicationKind="live-changes", ProtectedOrigins=protectedOrigins };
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
