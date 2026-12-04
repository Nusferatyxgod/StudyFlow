using System.Diagnostics;
using StudyFlow.Shared;

record ComputerFallbackReport(int Placed, int CandidatesChecked, long ElapsedMs, bool LimitReached);

static class ComputerRoomFallback
{
    internal const string PublicStatus = "computer-room-fallback";
    internal const string Warning = "Резервная аудитория: компьютеров нет или их наличие не подтверждено. Пара не отменена; уточните формат у преподавателя.";
    internal static bool IsComputer(CatalogItem equipment) =>
        equipment.Name.Trim().Equals("Компьютеры", StringComparison.OrdinalIgnoreCase) ||
        equipment.Name.Trim().Equals("ПК", StringComparison.OrdinalIgnoreCase);
    internal static bool HasAll(CatalogItem room, int[] required) =>
        required.Length == 0 || room.EquipmentKnown && required.All(room.EquipmentIds.Contains);

    // All non-computer requirements still apply, even when the room has no inventory.
    internal static bool Allows(CatalogItem room, int[] required, IEnumerable<CatalogItem> equipment) =>
        Allows(room, required, equipment.Where(IsComputer).Select(e => e.Id).ToHashSet());
    private static bool Allows(CatalogItem room, int[] required, HashSet<int> computerIds) =>
        required.Any(computerIds.Contains) && !HasAll(room, required) &&
        (room.EquipmentKnown || required.All(computerIds.Contains)) &&
        required.All(id => computerIds.Contains(id) || room.EquipmentIds.Contains(id));


    internal static (CalculatedLesson[] Lessons, ComputerFallbackReport Report) Fill(
        PreparedCalculation input, CalculatedLesson[] seed, TimeSpan budget, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var result = seed.ToList();
        var checks = 0;
        var placed = 0;
        var didLimit = false;
        if (budget <= TimeSpan.Zero) return (seed, new(0, 0, 0, true));
        var index = new OccupancyIndex(input.Occupied);
        // Reject same-start occupation with an O(1) lookup. The full overlap
        // check below still catches longer/shifted intervals and ambiguous keys.
        var roomsAtStart = new Dictionary<(DateOnly Date, TimeOnly Start), HashSet<int>>();
        HashSet<int> RoomSet(DateOnly date, TimeOnly start)
        {
            if (!roomsAtStart.TryGetValue((date, start), out var busy)) roomsAtStart[(date, start)] = busy = [];
            return busy;
        }
        foreach (var fixedLesson in input.Occupied)
        {
            ct.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(fixedLesson.Date, "yyyy-MM-dd", out var date) ||
                !TimeOnly.TryParseExact(fixedLesson.StartsAt, "HH:mm", out var start) ||
                !TimeOnly.TryParseExact(fixedLesson.EndsAt, "HH:mm", out var end) || start >= end) continue;
            foreach (var key in fixedLesson.Rooms)
                if (key.StartsWith("rooms:id:", StringComparison.Ordinal) &&
                    int.TryParse(key.AsSpan("rooms:id:".Length), out var roomId))
                    RoomSet(date, start).Add(roomId);
        }
        for (var i = 0; i < seed.Length; i++)
        {
            RoomSet(seed[i].Date, seed[i].StartsAt).Add(seed[i].RoomId);
            index.Add(WorkloadCalculation.ToOccupancy("основной расчёт", i + 1, seed[i]));
        }
        var weeks = input.Weeks.ToDictionary(w => (w.WorkloadId, w.Week), w => w.Count);
        foreach (var l in seed)
        {
            var key = (l.WorkloadId, WorkloadCalculation.WeekStart(l.Date));
            weeks[key] = weeks.GetValueOrDefault(key) + 1;
        }
        var counts = seed.GroupBy(x => x.WorkloadId).ToDictionary(g => g.Key, g => g.Count());
        var blocks = input.Blocks.ToLookup(x => (x.Input.Kind, x.Input.ResourceId));
        var equipment = input.Data["equipment"].ToDictionary(e => e.Id);
        var computerIds = equipment.Values.Where(IsComputer).Select(e => e.Id).ToHashSet();
        var people = input.Data["groups"].ToDictionary(g => g.Id);
        // Only rooms assigned by this reserve pass may move. Published lessons and
        // assignments from the strict pass are immutable.
        var movable = new Dictionary<(DateOnly Date, TimeOnly Start, int Room), (int Result, int Ordinal)>();
        var candidatesByLoad = new Dictionary<int, int[]>();
        bool CheckBudget()
        {
            if (++checks > 300000 || watch.Elapsed >= budget) { didLimit = true; return false; }
            if ((checks & 127) == 0) ct.ThrowIfCancellationRequested();
            return true;
        }

        bool TryRelocate(LessonInput early, OccupiedLesson earlyOcc, WorkloadParticipant[] participants, int[] rooms, out int chosenRoom)
        {
            var date = early.Date;
            var start = early.StartsAt;
            var busy = RoomSet(date, start);
            var seen = new HashSet<int>();
            var changes = new List<(int OldRoom, int NewRoom, int Result, int Ordinal)>();

            int FindRoom(LessonInput candidate, OccupiedLesson occurrence, WorkloadParticipant[] members, int[] options, int depth)
            {
                if (depth > 16) return 0;
                foreach (var room in options)
                {
                    if (seen.Contains(room)) continue;
                    if (!CheckBudget()) return 0;
                    if (UnavailabilityStore.Conflict(candidate with { RoomId = room },
                        blocks[("rooms", room)], members) is not null) continue;
                    var withRoom = occurrence with { Rooms = [$"rooms:id:{room}"] };
                    var neighbours = index.Neighbours(withRoom);
                    if (busy.Contains(room))
                    {
                        if (!movable.TryGetValue((date, start, room), out var occupant)) continue;
                        var lesson = result[occupant.Result];
                        if (lesson.EndsAt != early.EndsAt) continue;
                        var previous = index.Entry(occupant.Ordinal);
                        var availability = ScheduleOccupancy.Validate(withRoom, null,
                            neighbours.Where(other => !ReferenceEquals(other, previous) && !ReferenceEquals(other, occurrence)));
                        if (availability.Error is not null || availability.Warnings.Length != 0) continue;
                        seen.Add(room);
                        var request = new LessonInput(lesson.Participants[0].GroupId, lesson.TeacherId, lesson.SubjectId, 0,
                            date, start, lesson.EndsAt, lesson.EquipmentIds);
                        var alternate = FindRoom(request, previous, lesson.Participants, candidatesByLoad[lesson.WorkloadId], depth + 1);
                        if (alternate != 0)
                        {
                            changes.Add((room, alternate, occupant.Result, occupant.Ordinal));
                            return room;
                        }
                        if (didLimit) return 0;
                    }
                    else
                    {
                        var availability = ScheduleOccupancy.Validate(withRoom, null,
                            neighbours.Where(other => !ReferenceEquals(other, occurrence)));
                        if (availability.Error is null && availability.Warnings.Length == 0) return room;
                    }
                }
                return 0;
            }

            chosenRoom = FindRoom(early, earlyOcc, participants, rooms, 0);
            if (chosenRoom == 0) return false;
            foreach (var (oldRoom, newRoom, position, ordinal) in changes)
            {
                index.ChangeRoom(ordinal, newRoom);
                result[position] = result[position] with { RoomId = newRoom };
                movable.Remove((date, start, oldRoom));
                movable.Add((date, start, newRoom), (position, ordinal));
                busy.Add(newRoom);
            }
            return true;
        }

        var dates = input.Slots.OrderBy(s => s.Date.DayOfWeek == DayOfWeek.Saturday)
            .ThenBy(s => s.Start >= new TimeOnly(17, 45)).ThenBy(s => s.Date).ThenBy(s => s.Start)
            .Select(s => (Slot: s, Week: WorkloadCalculation.WeekStart(s.Date))).ToArray();
        var orderedWorkloads = input.Workloads.OrderBy(w => w.Input.TeacherIds.Length)
            .ThenByDescending(w => w.Input.Participants.Length).ThenBy(w => w.Id).ToArray();
        // Keep the entire greedy result even if the remaining repair budget runs out.
        foreach (var repair in new[] { false, true })
        {
            foreach (var w in orderedWorkloads)
            {
                ct.ThrowIfCancellationRequested();
                if (watch.Elapsed >= budget) { didLimit = true; goto Finish; }
                var load = w.Input;
                var target = load.LessonCount - input.Assigned.GetValueOrDefault(w.Id);
                var ordinal = counts.GetValueOrDefault(w.Id);
                if (ordinal >= target || !load.EquipmentIds.Any(computerIds.Contains) ||
                    load.EquipmentIds.Any(id => !equipment.ContainsKey(id)) || !input.Data["subjects"].Any(s => s.Id == load.SubjectId)) continue;
                var groups = load.Participants.Select(p => people.GetValueOrDefault(p.GroupId)).ToArray();
                var rooms = input.Data["rooms"].Where(r => CapacityPolicy.Allows(groups, r, false, out _) &&
                    (HasAll(r, load.EquipmentIds) || Allows(r, load.EquipmentIds, computerIds)))
                    .Select(r => (Id: r.Id, Waiver: !HasAll(r, load.EquipmentIds)))
                    .OrderBy(x => x.Waiver).ThenBy(x => x.Id).ToArray();
                var teachers = input.Data["teachers"].Where(t => load.TeacherIds.Contains(t.Id) && t.SubjectIds.Contains(load.SubjectId)).OrderBy(t => t.Id).ToArray();
                if (rooms.Length == 0 || teachers.Length == 0 || teachers.Length != load.TeacherIds.Length) continue;
                var reserveRooms = rooms.Where(r => r.Waiver).Select(r => r.Id).ToArray();
                candidatesByLoad[w.Id] = reserveRooms;
                var groupBlocks = load.Participants.Select(p => p.GroupId).Distinct().SelectMany(id => blocks[("groups", id)]).ToArray();
                // Always exhaust matching rooms before using the reserve, even if a reserve is earlier.
                foreach (var status in repair ? new[] { true } : [false, true])
                {
                    var candidates = rooms.Where(r => r.Waiver == status).ToArray();
                    if (candidates.Length == 0 || ordinal >= target) continue;
                    foreach (var (slot, week) in dates)
                    {
                        if (ordinal >= target) break;
                        if (++checks > 300000 || watch.Elapsed >= budget) { didLimit = true; goto Finish; }
                        if ((checks & 127) == 0) ct.ThrowIfCancellationRequested();
                        if (slot.Date < load.From || slot.Date > load.To ||
                            !CalendarStore.AllowsWeek(input.Calendar.Input, load, slot.Date) || (slot.End - slot.Start).TotalMinutes < load.DurationMinutes ||
                            load.WeeklyLimit(week) is { } max && weeks.GetValueOrDefault((w.Id, week)) >= max) continue;
                        var end = slot.Start.AddMinutes(load.DurationMinutes);
                        var busyAtStart = RoomSet(slot.Date, slot.Start);
                        if (repair && !candidates.Any(r => movable.ContainsKey((slot.Date, slot.Start, r.Id)))) continue;
                        CalculatedLesson? chosen = null;
                        foreach (var teacher in teachers)
                        {
                            var early = new LessonInput(load.Participants[0].GroupId, teacher.Id, load.SubjectId, 0, slot.Date, slot.Start, end, load.EquipmentIds);
                            if (UnavailabilityStore.Conflict(early, groupBlocks.Concat(blocks[("teachers", teacher.Id)]), load.Participants) is not null) continue;
                            var earlyOcc = new OccupiedLesson("резервный проход", index.Count + 1, slot.Date.ToString("yyyy-MM-dd"),
                                slot.Start.ToString("HH:mm"), end.ToString("HH:mm"),
                                load.Participants.Select(p => new OccupiedGroup([$"groups:id:{p.GroupId}"], p.Subgroup)).ToArray(), [$"teachers:id:{teacher.Id}"], []);
                            var earlyCheck = ScheduleOccupancy.Validate(earlyOcc, null, index.Neighbours(earlyOcc));
                            if (earlyCheck.Error is not null || earlyCheck.Warnings.Length != 0) continue;
                            var ordinalInIndex = index.Count;
                            if (!repair)
                            {
                                foreach (var room in candidates)
                                {
                                    if (busyAtStart.Contains(room.Id)) continue;
                                    if (++checks > 300000 || watch.Elapsed >= budget) { didLimit = true; goto Finish; }
                                    if (UnavailabilityStore.Conflict(early with { RoomId = room.Id }, blocks[("rooms", room.Id)], load.Participants) is not null) continue;
                                    var occupancy = earlyOcc with { Rooms = [$"rooms:id:{room.Id}"] };
                                    var availability = ScheduleOccupancy.Validate(occupancy, null, index.Neighbours(occupancy));
                                    if (availability.Error is not null || availability.Warnings.Length != 0) continue;
                                    chosen = new(w.Id, ordinal + 1, load.SubjectId, load.Kind, load.Participants, teacher.Id, room.Id, slot.Date, slot.Start, end,
                                        load.EquipmentIds, CalendarStore.WeekLabel(input.Calendar.Input, slot.Date), ComputerRoomFallback: status);
                                    busyAtStart.Add(room.Id);
                                    index.Add(occupancy);
                                    break;
                                }
                            }
                            if (repair && TryRelocate(early, earlyOcc, load.Participants, reserveRooms, out var recoveredRoom))
                            {
                                chosen = new(w.Id, ordinal + 1, load.SubjectId, load.Kind, load.Participants, teacher.Id, recoveredRoom,
                                    slot.Date, slot.Start, end, load.EquipmentIds, CalendarStore.WeekLabel(input.Calendar.Input, slot.Date),
                                    ComputerRoomFallback: true);
                                busyAtStart.Add(recoveredRoom);
                                index.Add(earlyOcc with { Rooms = [$"rooms:id:{recoveredRoom}"] });
                            }
                            if (didLimit) goto Finish;
                            if (chosen is not null)
                            {
                                if (status) movable.Add((slot.Date, slot.Start, chosen.RoomId), (result.Count, ordinalInIndex));
                                break;
                            }
                        }
                        if (chosen is not null)
                        {
                            result.Add(chosen); ordinal++;
                            counts[w.Id] = ordinal;
                            weeks[(w.Id, week)] = weeks.GetValueOrDefault((w.Id, week)) + 1;
                            if (status) placed++;
                        }
                    }
                }
            }
        }
        Finish:
        ct.ThrowIfCancellationRequested();
        return (result.ToArray(), new(placed, Math.Min(checks, 300000), watch.ElapsedMilliseconds, didLimit));
    }
}
