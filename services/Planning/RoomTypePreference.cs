using System.Text.RegularExpressions;
using StudyFlow.Shared;

static partial class RoomTypePreference
{
    internal enum Kind { None, Lecture, Lab, Practice, Sport }
    internal const string Warning = "Некоторые пары поставлены в аудитории другого или неизвестного типа. Это не отменяет проверок вместимости и требуемого оборудования.";

    internal static Kind For(string kind, string? subject)
    {
        var label = kind.Trim();
        if (Lecture().IsMatch(label)) return Kind.Lecture;
        if (Sport().IsMatch(label) || subject is not null && Sport().IsMatch(subject)) return Kind.Sport;
        if (Lab().IsMatch(label)) return Kind.Lab;
        if (Practice().IsMatch(label)) return Kind.Practice;
        return Kind.None;
    }

    internal static bool Mismatch(Kind kind, string? roomType) => kind switch
    {
        Kind.Lecture => roomType is not "Лекционная",
        Kind.Lab => roomType is not ("Лаборатория" or "Компьютерная"),
        Kind.Practice => roomType is not "Практическая",
        Kind.Sport => roomType is not "Спортивная",
        _ => false
    };

    // Improve only room assignments after the full schedule is placed. Time, attendance,
    // teachers, strict equipment, and prior capacity status never change.
    internal static CalculatedLesson[] Improve(PreparedCalculation input, IReadOnlyList<CalculatedLesson> seed, CancellationToken ct)
    {
        var rooms = input.Data["rooms"].ToDictionary(r => r.Id);
        var subjects = input.Data["subjects"].ToDictionary(s => s.Id, s => s.Name);
        var kinds = input.Workloads.ToDictionary(w => w.Id, w => For(w.Input.Kind, subjects.GetValueOrDefault(w.Input.SubjectId)));
        var result = seed.Select(l => l with { RoomTypeMismatch = Mismatch(kinds[l.WorkloadId], rooms[l.RoomId].RoomType) }).ToArray();
        if (!result.Any(l => l.RoomTypeMismatch && !l.ComputerRoomFallback)) return result;

        var index = new OccupancyIndex(input.Occupied);
        int Ordinal(int i) => input.Occupied.Length + i;
        var positions = new Dictionary<OccupiedLesson, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < result.Length; i++)
        {
            var placed = WorkloadCalculation.ToOccupancy("расставленное занятие", i + 1, result[i]);
            index.Add(placed); positions.Add(placed, i);
        }

        var groups = input.Data["groups"].ToDictionary(g => g.Id);
        var groupLists = input.Workloads.ToDictionary(w => w.Id, w => w.Input.Participants.Select(p => groups.GetValueOrDefault(p.GroupId)).ToArray());
        var blocks = input.Blocks.Where(b => b.Input.Kind == "rooms").ToLookup(b => b.Input.ResourceId);
        bool Compatible(CalculatedLesson item, CatalogItem room) =>
            CapacityPolicy.Allows(groupLists[item.WorkloadId], room, input.Request.AllowUnverifiedCapacity, out var uncheckedCapacity) &&
            uncheckedCapacity == item.CapacityUnchecked && ComputerRoomFallback.HasAll(room, item.EquipmentIds);
        bool FreeFor(CalculatedLesson item, int room) => UnavailabilityStore.Conflict(
            new LessonInput(item.Participants[0].GroupId, item.TeacherId, item.SubjectId, room, item.Date, item.StartsAt, item.EndsAt, item.EquipmentIds),
            blocks[room], item.Participants) is null;

        var eligible = new Dictionary<(int Workload, bool CapacityUnchecked), CatalogItem[]>();
        var attempts = 0;
        const int searchLimit = 100000;
        for (var i = 0; i < result.Length && attempts < searchLimit; i++)
        {
            ct.ThrowIfCancellationRequested();
            var lesson = result[i];
            if (!lesson.RoomTypeMismatch || lesson.ComputerRoomFallback) continue;
            var key = (lesson.WorkloadId, lesson.CapacityUnchecked);
            if (!eligible.TryGetValue(key, out var choices))
                eligible[key] = choices = rooms.Values.Where(room => !Mismatch(kinds[lesson.WorkloadId], room.RoomType) && Compatible(lesson, room))
                    .OrderBy(room => room.Name, StringComparer.Ordinal).ThenBy(room => room.Id).ToArray();
            foreach (var room in choices)
            {
                ct.ThrowIfCancellationRequested();
                if (++attempts > searchLimit) break;
                if (!FreeFor(lesson, room.Id)) continue;
                var proposed = index.Entry(Ordinal(i)) with { Groups = [], Teachers = [], Rooms = [$"rooms:id:{room.Id}"] };
                var owners = index.Neighbours(proposed).Where(l => l.Rooms.Contains(proposed.Rooms[0])).ToArray();
                if (owners.Length == 1 && positions.TryGetValue(owners[0], out var j))
                {
                    var other = result[j];
                    // Swap rooms only for exactly coincident pairs and when the other pair's preference does not worsen.
                    var previousRoom = rooms[lesson.RoomId];
                    var otherMismatch = Mismatch(kinds[other.WorkloadId], previousRoom.RoomType);
                    if (other.Date != lesson.Date || other.StartsAt != lesson.StartsAt || other.EndsAt != lesson.EndsAt ||
                        other.ComputerRoomFallback || otherMismatch && !other.RoomTypeMismatch ||
                        !Compatible(other, previousRoom) || !FreeFor(other, previousRoom.Id)) continue;
                    SetRoom(j, previousRoom.Id, otherMismatch);
                }
                else if (owners.Length != 0) continue;
                SetRoom(i, room.Id, false);
                break;
            }
        }
        return result;

        void SetRoom(int i, int room, bool mismatch)
        {
            var ordinal = Ordinal(i);
            positions.Remove(index.Entry(ordinal));
            index.ChangeRoom(ordinal, room);
            positions.Add(index.Entry(ordinal), i);
            result[i] = result[i] with { RoomId = room, RoomTypeMismatch = mismatch };
        }
    }

    [GeneratedRegex(@"^(?:лек|лекц|лекция|лекционное\s+занятие|лк|lecture)(?:\b|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Lecture();
    [GeneratedRegex(@"^(?:лаб|лабораторная|лабораторное|лабораторные|лр|lab|laboratory)(?:\b|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Lab();
    [GeneratedRegex(@"^(?:практ|практика|практическое|практические|пр|сем|семинар|семинарское|practice|practical|seminar)(?:\b|\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Practice();
    [GeneratedRegex(@"(?:\bспорт(?:ивн\w*\s+(?:заняти\w*|подготов\w*))?\b|\bфизическ\w*\s+(?:культур\w*|воспитан\w*))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sport();
}