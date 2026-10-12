// Назначение относится к одной проекции пары, а не к общей привязке исходного ресурса.
static class ImportedLessonEditor
{
    public static ImportedLesson Assign(ImportDocument document, ImportedLesson previous, ImportedLesson lesson,
        int? teacherId, int? roomId, Dictionary<string, CatalogItem[]> catalog)
    {
        teacherId ??= previous.AssignedTeacherId;
        roomId ??= previous.AssignedRoomId;
        if (teacherId is <= 0 || roomId is <= 0) throw new InvalidDataException("Выберите существующего преподавателя и аудиторию.");
        if (teacherId is { } tid)
        {
            var teacher = catalog["teachers"].SingleOrDefault(x => x.Id == tid) ?? throw new InvalidDataException("Выбранный преподаватель удалён. Обновите справочники.");
            // Один назначаемый преподаватель не заменяет молча нескольких исходных.
            if ((previous.Source is { } source && source.GetProperty("teacherIds") is { ValueKind: System.Text.Json.JsonValueKind.Array } ids && ids.GetArrayLength() > 1) || (previous.Source is null && previous.AssignedTeacherId is null && previous.Teacher.Contains(',')))
                throw new InvalidDataException("В источнике несколько преподавателей. Замена полного состава этим редактором пока не поддерживается.");
            lesson = lesson with { AssignedTeacherId = tid, Teacher = teacher.Name };
        }
        if (roomId is { } rid)
        {
            var room = catalog["rooms"].SingleOrDefault(x => x.Id == rid) ?? throw new InvalidDataException("Выбранная аудитория удалена. Обновите справочники.");
            lesson = lesson with { AssignedRoomId = rid, Room = room.Name };
        }
        var changed = document with { Lessons = document.Lessons.Select(x => x.Id == lesson.Id ? lesson : x).ToArray() };
        var mappings = DgtuImport.Map(changed, catalog).ToDictionary(x => x.Key);
        int Resolve(string key) => mappings.TryGetValue(key, out var map) && map.CatalogId is { } id && map.Status != "missing"
            ? id : throw new InvalidDataException("Сначала сопоставьте дисциплину и группы занятия со справочниками.");
        if (teacherId is { } assignedTeacher)
        {
            var subject = Resolve(DgtuImport.SubjectKey(lesson));
            if (!catalog["teachers"].Single(x => x.Id == assignedTeacher).SubjectIds.Contains(subject))
                throw new InvalidDataException("Преподаватель не закреплён за дисциплиной этого занятия.");
        }
        if (roomId is { } assignedRoom)
        {
            var room = catalog["rooms"].Single(x => x.Id == assignedRoom);
            var groups = lesson.Participants.Select(p => Resolve(DgtuImport.GroupKey(p))).Distinct()
                .Select(id => catalog["groups"].Single(x => x.Id == id)).ToArray();
            if (room.Capacity is null || groups.Any(x => x.StudentCount is null))
                throw new InvalidDataException("Неизвестна вместимость или численность. Уточните справочники перед сменой аудитории.");
            if (groups.Sum(x => (long)x.StudentCount!.Value) > room.Capacity)
                throw new InvalidDataException("Недостаточно мест для всех групп занятия. Пока численность подгруппы неизвестна, учитывается вся группа.");
        }
        var oldMappings = DgtuImport.Map(document, catalog).ToDictionary(x => x.Key);
        if (DraftScheduler.Unavailable(lesson, changed, mappings) && (teacherId is not null || roomId is not null || !DraftScheduler.Unavailable(previous, document, oldMappings)))
            throw new InvalidDataException("Преподаватель или аудитория недоступны в выбранное время.");
        // Исходные конфликты можно исправлять по одному: блокируются новые пересечения.
        foreach (var other in document.Lessons.Where(x => x.Id != lesson.Id && DgtuImport.ValidTime(x)))
        {
            var added = DraftScheduler.ConflictKinds(lesson, other, mappings).Except(DraftScheduler.ConflictKinds(previous, other, oldMappings)).ToArray();
            if (added.Length > 0) throw new InvalidDataException($"Новое пересечение с занятием №{other.Id}: {string.Join(", ", added)} заняты.");
        }
        return lesson;
    }
}
