using System.Text.Json;
using Npgsql;

record WorkloadCalculationInput(int CalendarId, int[] WorkloadIds);
record CalculatedLesson(int WorkloadId, int Number, int SubjectId, string Kind, WorkloadParticipant[] Participants,
    int TeacherId, int RoomId, DateOnly Date, TimeOnly StartsAt, TimeOnly EndsAt, int[] EquipmentIds);
record UnplacedWorkload(int WorkloadId, int Count, string Reason);

sealed class WorkloadCalculation(NpgsqlDataSource source, CatalogClient catalog, OccupancyReader occupancy)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<IResult> Preview(WorkloadCalculationInput request, HttpContext http, CancellationToken ct)
    {
        if (request.CalendarId <= 0 || request.WorkloadIds is null || request.WorkloadIds.Length is < 1 or > 50 || request.WorkloadIds.Any(x => x <= 0) || request.WorkloadIds.Distinct().Count() != request.WorkloadIds.Length)
            return Results.BadRequest(new { message = "Выберите календарь и от 1 до 50 разных записей нагрузки." });
        var data = await catalog.ReadAsync(http, ct);
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        CalendarItem calendar;
        await using (var cmd = new NpgsqlCommand("SELECT version,payload::text FROM planning_calendars WHERE id=$1", connection, tx))
        {
            cmd.Parameters.AddWithValue(request.CalendarId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.BadRequest(new { message = "Календарь не найден. Обновите список." });
            calendar = new(request.CalendarId, reader.GetInt32(0), JsonSerializer.Deserialize<CalendarInput>(reader.GetString(1), Json)!);
        }
        var workloads = new List<WorkloadItem>();
        await using (var cmd = new NpgsqlCommand("SELECT id,version,payload::text FROM planning_workload WHERE id=ANY($1) ORDER BY id", connection, tx))
        {
            cmd.Parameters.AddWithValue(request.WorkloadIds);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) workloads.Add(new(reader.GetInt32(0), reader.GetInt32(1), JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(2), Json)!));
        }
        if (workloads.Count != request.WorkloadIds.Length) return Results.BadRequest(new { message = "Одна из записей нагрузки удалена. Обновите список." });
        if (workloads.Sum(w => w.Input.LessonCount) > 200) return Results.BadRequest(new { message = "В одном расчёте допустимо не более 200 занятий." });
        var slots = new List<(DateOnly Date, TimeOnly Start, TimeOnly End)>();
        for (var day = calendar.Input.From; day <= calendar.Input.To; day = day.AddDays(1))
        {
            if (calendar.Input.ExcludedDates.Contains(day)) continue;
            var weekday = day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;
            slots.AddRange(calendar.Input.Slots.Where(s => s.Weekday == weekday).Select(s => (day, s.StartsAt, s.EndsAt)));
        }
        if (slots.Count > 5000) return Results.BadRequest(new { message = "В календаре более 5000 интервалов. Сократите период или число интервалов." });
        var dates = slots.Select(s => s.Date.ToString("yyyy-MM-dd")).Distinct().ToArray();
        var occupied = dates.Length == 0 ? [] : await occupancy.Read(connection, tx, data, dates, null, null, ct);
        var byDate = occupied.ToLookup(x => x.Date);
        var blocks = await UnavailabilityStore.Read(connection, tx, ct);
        var placed = new List<CalculatedLesson>();
        var placedOccupancy = new List<OccupiedLesson>();
        var unplaced = new List<UnplacedWorkload>();
        var warnings = new HashSet<string>();
        long attempts = 0;
        long comparisons = 0;
        foreach (var workload in workloads.OrderBy(w => w.Input.TeacherIds.Length).ThenByDescending(w => w.Input.Participants.Length).ThenBy(w => w.Id))
        {
            var input = workload.Input;
            var groups = input.Participants.Select(p => data["groups"].FirstOrDefault(g => g.Id == p.GroupId)).ToArray();
            var teachers = data["teachers"].Where(t => input.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(input.SubjectId)).OrderBy(t => t.Name).ThenBy(t => t.Id).ToArray();
            var invalid = !data["subjects"].Any(x => x.Id == input.SubjectId) || groups.Any(g => g is null) || input.EquipmentIds.Any(id => !data["equipment"].Any(e => e.Id == id));
            var missingSize = groups.Any(g => g?.StudentCount is null);
            var capacity = groups.Where(g => g is not null).DistinctBy(g => g!.Id).Sum(g => g!.StudentCount ?? 0);
            var rooms = data["rooms"].Where(r => r.Capacity >= capacity && (input.EquipmentIds.Length == 0 || r.EquipmentKnown && input.EquipmentIds.All(r.EquipmentIds.Contains))).OrderBy(r => r.Name).ThenBy(r => r.Id).ToArray();
            string? reason = invalid ? "Запись справочника удалена; исправьте нагрузку." : input.TeacherIds.Length == 0 ? "Допустимые преподаватели не указаны." :
                teachers.Length != input.TeacherIds.Length ? "Выбранный преподаватель удалён или больше не закреплён за дисциплиной." : missingSize ? "Численность группы неизвестна; вместимость проверить невозможно." :
                rooms.Length == 0 ? "Нет аудитории с подтверждённой вместимостью и необходимым оснащением." : null;
            if (reason is not null) { unplaced.Add(new(workload.Id, input.LessonCount, reason)); continue; }
            var matching = slots.Where(s => s.Date >= input.From && s.Date <= input.To && (s.End - s.Start).TotalMinutes >= input.DurationMinutes).ToArray();
            for (var number = 1; number <= input.LessonCount; number++)
            {
                CalculatedLesson? chosen = null;
                foreach (var slot in matching)
                {
                    foreach (var teacher in teachers)
                    {
                        foreach (var room in rooms)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (++attempts > 300000) return Results.BadRequest(new { message = "Превышен предел поиска. Сократите период, набор нагрузки или число вариантов ресурсов." });
                            comparisons += blocks.Count;
                            if (comparisons > 5000000) return Results.BadRequest(new { message = "Превышен предел проверки занятости. Сократите период или набор нагрузки." });
                            var end = slot.Start.AddMinutes(input.DurationMinutes);
                            var manual = new StudyFlow.Shared.LessonInput(input.Participants[0].GroupId, teacher.Id, input.SubjectId, room.Id, slot.Date, slot.Start, end, input.EquipmentIds);
                            if (UnavailabilityStore.Conflict(manual, blocks) is not null) continue;
                            var candidate = new OccupiedLesson("результат расчёта", placed.Count + 1, slot.Date.ToString("yyyy-MM-dd"), slot.Start.ToString("HH:mm"), end.ToString("HH:mm"),
                                input.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{teacher.Id}"], [$"rooms:id:{room.Id}"]);
                            var neighbours = byDate[candidate.Date].Concat(placedOccupancy.Where(p => p.Date == candidate.Date)).ToArray();
                            comparisons += neighbours.Length;
                            if (comparisons > 5000000) return Results.BadRequest(new { message = "Превышен предел проверки занятости. Сократите период или набор нагрузки." });
                            var result = ScheduleOccupancy.Validate(candidate, null, neighbours);
                            if (result.Error is not null) continue;
                            warnings.UnionWith(result.Warnings);
                            chosen = new(workload.Id, number, input.SubjectId, input.Kind, input.Participants, teacher.Id, room.Id, slot.Date, slot.Start, end, input.EquipmentIds);
                            placedOccupancy.Add(candidate); break;
                        }
                        if (chosen is not null) break;
                    }
                    if (chosen is not null) break;
                }
                if (chosen is null) { unplaced.Add(new(workload.Id, input.LessonCount - number + 1, "В календаре не найден свободный вариант. Последовательный поиск не гарантирует, что решения не существует.")); break; }
                placed.Add(chosen);
            }
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { calendarId = calendar.Id, calendarVersion = calendar.Version, workloadVersions = workloads.Select(w => new { w.Id, w.Version }), placed, unplaced, warnings,
            notice = "Предварительный последовательный расчёт без оптимизации. Вместимость подгрупп проверяется по численности полных групп. Результат не сохраняется и не публикуется; применение ещё не реализовано." });
    }
}
