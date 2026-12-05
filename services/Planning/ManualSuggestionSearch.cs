using System.Globalization;
using StudyFlow.Shared;

record SuggestionInput(int GroupId, int SubjectId, DateOnly Date, TimeSlot[] Slots, int[]? EquipmentIds);

static class ManualSuggestionSearch
{
    internal record Result(LessonInput[] Options, string[] Warnings, int QualifiedTeachers, int EligibleRooms);

    internal static Result Find(SuggestionInput request, IReadOnlyList<(TimeOnly Start, TimeOnly End)> intervals,
        Dictionary<string, CatalogItem[]> data, IReadOnlyList<OccupiedLesson> occupied,
        IReadOnlyList<UnavailabilityItem> blocks, CancellationToken ct)
    {
        const int maxOptions = 50;
        ct.ThrowIfCancellationRequested();
        var teachers = data["teachers"].Where(x => x.SubjectIds.Contains(request.SubjectId))
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => (x.Id, Key: $"teachers:id:{x.Id}")).ToArray();
        if (teachers.Length == 0) return new([], [], 0, 0);
        var equipment = request.EquipmentIds ?? [];
        var date = request.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var groupKey = $"groups:id:{request.GroupId}";
        LessonInput Candidate(int teacher, int room, (TimeOnly Start, TimeOnly End) slot) =>
            new(request.GroupId, teacher, request.SubjectId, room, request.Date, slot.Start, slot.End, equipment);
        var rooms = data["rooms"].Where(x => CatalogClient.Validate(Candidate(teachers[0].Id, x.Id, intervals[0]), data) is null)
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => (x.Id, Key: $"rooms:id:{x.Id}")).ToArray();
        if (rooms.Length == 0) return new([], [], teachers.Length, 0);

        var options = new List<LessonInput>(maxOptions);
        var warn = false;
        foreach (var slot in intervals.OrderBy(x => x.Start))
        {
            var start = slot.Start.ToString("HH:mm", CultureInfo.InvariantCulture);
            var end = slot.End.ToString("HH:mm", CultureInfo.InvariantCulture);
            var busyTeachers = new HashSet<string>(StringComparer.Ordinal);
            var busyRooms = new HashSet<string>(StringComparer.Ordinal);
            var groupBusy = false;
            var uncertain = false;
            foreach (var other in occupied)
            {
                ct.ThrowIfCancellationRequested();
                if (!ScheduleOccupancy.Overlaps(date, start, end, other)) continue;
                // Whole-group candidates conflict with any subgroup. Keep uncertainty
                // even for unmatched resource labels outside the candidate's known IDs.
                if (other.Groups.Any(g => g.Keys.Contains(groupKey))) { groupBusy = true; break; }
                uncertain |= other.Uncertain;
                busyTeachers.UnionWith(other.Teachers);
                busyRooms.UnionWith(other.Rooms);
            }
            if (groupBusy) continue;
            foreach (var block in blocks)
            {
                ct.ThrowIfCancellationRequested();
                var input = block.Input;
                if (!input.AppliesAt(request.Date, slot.Start, slot.End)) continue;
                if (input.Kind == "groups" && input.ResourceId == request.GroupId) { groupBusy = true; break; }
                if (input.Kind == "teachers") busyTeachers.Add($"teachers:id:{input.ResourceId}");
                if (input.Kind == "rooms") busyRooms.Add($"rooms:id:{input.ResourceId}");
            }
            if (groupBusy) continue;
            var freeTeachers = teachers.Where(t => !busyTeachers.Contains(t.Key)).ToArray();
            var freeRooms = rooms.Where(r => !busyRooms.Contains(r.Key)).ToArray();
            if (freeTeachers.Length == 0 || freeRooms.Length == 0) continue;
            warn |= uncertain;
            // After 50 options we still check whether each subsequent slot contributes a warning.
            if (options.Count == maxOptions) continue;
            foreach (var teacher in freeTeachers)
            {
                foreach (var room in freeRooms)
                {
                    options.Add(Candidate(teacher.Id, room.Id, slot));
                    if (options.Count == maxOptions) break;
                }
                if (options.Count == maxOptions) break;
            }
        }
        return new(options.ToArray(), warn ? [ScheduleOccupancy.UncertainWarning] : [], teachers.Length, rooms.Length);
    }
}
