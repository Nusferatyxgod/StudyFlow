using System.Globalization;
using System.Text.Json;
using StudyFlow.Shared;

record ImportPublicationChange(string Action, PublicLesson? Before, PublicLesson? After);
record ImportPublicationPlan(Guid Id, Guid DraftId, int SourceVersion, long BaseRevision, ScheduleSnapshot Snapshot,
    int Added, int Changed, int Removed, int Unchanged, ImportPublicationChange[] Changes, bool ChangesTruncated, int[]? LessonIds = null,
    int PreservedLiveEdits = 0);
static class ImportPublicationModel
{
    public const string Notice = "Опубликован снимок источника с возможными ошибками. Вместимость, оснащение, квалификация и все пересечения не подтверждены. Это не результат автоматического составления расписания.";
    public static ImportPublicationPlan Build(Guid draftId, int version, ImportDocument document, ScheduleSnapshot current, int[]? lessonIds = null, Dictionary<string,CatalogItem[]>? catalog = null)
    {
        var mappings = catalog is null ? document.Mappings.ToDictionary(m=>m.Key) : DgtuImport.Map(document,catalog).ToDictionary(m=>m.Key);
        int? Id(string key) => mappings.TryGetValue(key,out var mapping) && mapping.Status!="missing" ? mapping.CatalogId : null;
        if (lessonIds is not null && (lessonIds.Length is < 1 or > 100000 || lessonIds.Any(x => x <= 0) || lessonIds.Distinct().Count() != lessonIds.Length))
            throw new InvalidDataException("Выберите от 1 до 100000 разных занятий этого черновика.");
        var selected = lessonIds?.ToHashSet();
        var prefix = $"import:{draftId}:";
        var known = document.Lessons.Concat(document.RemovedLessons ?? []).Select(l => l.Id).ToHashSet();
        foreach (var row in current.Lessons.Where(l => l.OriginKey?.StartsWith(prefix, StringComparison.Ordinal) == true))
            if (int.TryParse(row.OriginKey!.AsSpan(prefix.Length), out var lessonId)) known.Add(lessonId);
        if (selected is not null && selected.Any(x => !known.Contains(x)))
            throw new InvalidDataException("Выбранное занятие не принадлежит этому черновику. Обновите просмотр.");
        var protectedKeys = (current.ProtectedOrigins ?? []).ToHashSet(StringComparer.Ordinal);
        var preserved = known.Count(id => (selected is null || selected.Contains(id)) && protectedKeys.Contains(prefix + id));
        var lessons = document.Lessons.Where(l => (selected is null || selected.Contains(l.Id)) && !protectedKeys.Contains(prefix + l.Id)).ToArray();
        if (lessons.Any(l => !DgtuImport.ValidTime(l))) throw new InvalidDataException("Есть занятия с некорректными датой или временем. Исправьте их в черновике до публикации; строки не удаляются автоматически.");
        var selectedKeys = selected?.Select(id => prefix + id).ToHashSet(StringComparer.Ordinal);
        var owned = current.Lessons.Where(l => l.OriginKey?.StartsWith(prefix, StringComparison.Ordinal) == true &&
            (selectedKeys is null || selectedKeys.Contains(l.OriginKey!)) && !protectedKeys.Contains(l.OriginKey!)).ToDictionary(l => l.OriginKey!);
        var retained = current.Lessons.Where(l => !owned.ContainsKey(l.OriginKey ?? "")).ToArray();
        var maxId = current.Lessons.Concat(current.CancelledLessons ?? []).Select(l => l.Id).DefaultIfEmpty().Max();
        var imported = new List<PublicLesson>();
        var changes = new List<ImportPublicationChange>();
        int added = 0, changed = 0, removed = 0, unchanged = 0;
        foreach (var l in lessons)
        {
            var key = prefix + l.Id;
            owned.TryGetValue(key, out var old);
            var participants = l.Participants.Select(p => new PublicParticipant(p.Name, p.Subgroup,Id(DgtuImport.GroupKey(p)))).Distinct().ToArray();
            if (participants.Length == 0) throw new InvalidDataException("Нет участников занятия.");
            if (participants.Length > 500 || participants.Any(p => string.IsNullOrWhiteSpace(p.Group) || p.Group.Length > 150 || p.Subgroup < 0) || new[] { l.Subject, l.Teacher, l.Room }.Any(x => x.Length > 2000))
                throw new InvalidDataException("Занятие превышает допустимые размеры публичной модели: до 500 участников, названия групп до 150 и остальные подписи до 2000 символов.");
            var lesson = new PublicLesson(old?.Id ?? checked(++maxId), participants[0].Group,
                DateOnly.ParseExact(l.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("dd.MM.yyyy"), l.StartsAt, l.EndsAt,
                l.Subject, l.Teacher, l.Room, l.Date, participants, l.Kind, l.WeekTypeName ?? $"Тип недели источника №{l.WeekTypeId}",
                l.LessonNumber, l.IsReplacement, key, l.Source?.GetProperty("replacement").GetProperty("status").GetString(),
                l.AssignedTeacherId??Id(DgtuImport.TeacherKey(l)),l.AssignedRoomId??Id(DgtuImport.RoomKey(l)),participants[0].GroupId);
            imported.Add(lesson);
            if (old is null) { added++; changes.Add(new("added", null, lesson)); }
            else if (JsonSerializer.Serialize(old, DgtuImport.Json) != JsonSerializer.Serialize(lesson, DgtuImport.Json)) { changed++; changes.Add(new("changed", old, lesson)); }
            else unchanged++;
            owned.Remove(key);
        }
        foreach (var old in owned.Values) { removed++; changes.Add(new("removed", old, null)); }
        var rows = retained.Concat(imported).OrderBy(l => l.Id).ToArray();
        if (rows.Length > PublicScheduleLimits.MaxLessons) throw new InvalidDataException($"Публичный снимок не должен превышать {PublicScheduleLimits.MaxLessons} занятий.");
        var groups = (current.Groups ?? []).Concat(retained.SelectMany(l => l.Participants?.Select(p => p.Group) ?? [l.Group])).Concat(document.Groups.Select(g => g.Name)).Distinct().Order().ToArray();
        if (groups.Length > 5000) throw new InvalidDataException("Публичный снимок не должен превышать 5000 групп.");
        var snapshot = current with { Revision = 0, BaseRevision = current.Revision, Lessons = rows, Groups = groups, Notice = Notice, PublicationKind = null };
        return new(Guid.NewGuid(), draftId, version, current.Revision, snapshot, added, changed, removed, unchanged, changes.Take(100).ToArray(), changes.Count > 100, lessonIds, preserved);
    }
}
