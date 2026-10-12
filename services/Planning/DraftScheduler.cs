using System.Globalization;
using System.Text.Json;

record AvailabilityBlock(Guid Id, string Key, string Date, string StartsAt, string EndsAt, string Reason);
record TimeSlot(string StartsAt, string EndsAt);
record WorkloadRow(string Teacher, string Subject, string Kind, int Lessons, int Minutes);
record GroupWorkloadRow(string Group, int Subgroup, int Lessons, int Minutes);
record WorkloadReport(WorkloadRow[] Teachers, GroupWorkloadRow[] Groups, int InvalidTimes, string Notice);
record UnplacedLesson(int Id, string Reason);
record CalculationResult(Guid Id, int SourceVersion, TimeSlot[] Slots, ImportedLesson[] Placed,
    UnplacedLesson[] Unplaced, string Notice);
record CalculationInput(int Version, TimeSlot[] Slots);
record AvailabilityInput(int Version, AvailabilityBlock[] Blocks);

static class DraftScheduler
{
    private static int Minute(string time) => TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture).Hour * 60
        + TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture).Minute;
    private static bool Time(string value) => TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    private static bool Overlap(string aStart, string aEnd, string bStart, string bEnd) => string.CompareOrdinal(aStart, bEnd) < 0 && string.CompareOrdinal(aEnd, bStart) > 0;
    private static int Duration(ImportedLesson l) => Minute(l.EndsAt) - Minute(l.StartsAt);
    public static WorkloadReport Workload(ImportDocument document)
    {
        var lessons = document.Lessons.Where(DgtuImport.ValidTime).ToArray();
        return new(lessons.GroupBy(l => (l.Teacher, l.Subject, l.Kind)).Select(g => new WorkloadRow(g.Key.Teacher, g.Key.Subject, g.Key.Kind, g.Count(), g.Sum(Duration))).OrderBy(x => x.Teacher).ThenBy(x => x.Subject).ToArray(),
            lessons.SelectMany(l => l.Participants.Select(p => (Lesson: l, Participant: p))).GroupBy(x => (x.Participant.Name, x.Participant.Subgroup))
                .Select(g => new GroupWorkloadRow(g.Key.Name, g.Key.Subgroup, g.Select(x => x.Lesson.Id).Distinct().Count(), g.GroupBy(x => x.Lesson.Id).Sum(x => Duration(x.First().Lesson)))).OrderBy(x => x.Group).ThenBy(x => x.Subgroup).ToArray(),
            document.Lessons.Length - lessons.Length,
            "Это объём занятий в текущем снимке в астрономических минутах, а не нормативная годовая нагрузка. Подтверждённая общая пара считается один раз для преподавателя и один раз для каждой группы. Без подтверждения общих пар сумма может быть завышена. Академические часы, нормы и длительность учебного года из источника не выводятся.");
    }
    public static void ValidateAvailability(AvailabilityBlock[]? blocks, ImportMapping[] mappings)
    {
        if (blocks is null || blocks.Length > 2000 || blocks.Any(x => x is null) || blocks.Select(x => x.Id).Distinct().Count() != blocks.Length)
            throw new InvalidDataException("Допустимо до 2000 уникальных ограничений доступности.");
        foreach (var block in blocks)
        {
            if (block.Id == Guid.Empty || !mappings.Any(m => m.Key == block.Key && m.Kind is "teachers" or "rooms") ||
                !DateOnly.TryParseExact(block.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date.Year is < 2000 or > 2100 ||
                !Time(block.StartsAt) || !Time(block.EndsAt) || string.CompareOrdinal(block.StartsAt, block.EndsAt) >= 0 ||
                string.IsNullOrWhiteSpace(block.Reason) || block.Reason.Length > 300)
                throw new InvalidDataException("Укажите ресурс преподавателя/аудитории, дату, интервал HH:mm и причину недоступности.");
        }
    }
    private static bool Same(string first, string second, Dictionary<string, ImportMapping> mappings) => first == second ||
        first.StartsWith("teachers:", StringComparison.Ordinal) && second.StartsWith("teachers:", StringComparison.Ordinal) &&
        int.TryParse(first.Split(':')[1], out var sourceId) && sourceId > 0 && first.Split(':')[1] == second.Split(':')[1] ||
        mappings.TryGetValue(first, out var a) && mappings.TryGetValue(second, out var b) && a.Kind == b.Kind &&
        a.Status != "missing" && b.Status != "missing" && a.CatalogId is not null && a.CatalogId == b.CatalogId;
    public static bool Unavailable(ImportedLesson l, ImportDocument document, Dictionary<string, ImportMapping> mappings) =>
        (document.Availability ?? []).Any(b => b.Date == l.Date && Overlap(l.StartsAt, l.EndsAt, b.StartsAt, b.EndsAt)
            && (Same(b.Key, DgtuImport.TeacherKey(l), mappings) || Same(b.Key, DgtuImport.RoomKey(l), mappings)));
    internal static bool Conflicts(ImportedLesson a, ImportedLesson b, Dictionary<string, ImportMapping> mappings) =>
        a.Date == b.Date && Overlap(a.StartsAt, a.EndsAt, b.StartsAt, b.EndsAt) && (
            Same(DgtuImport.TeacherKey(a), DgtuImport.TeacherKey(b), mappings) || Same(DgtuImport.RoomKey(a), DgtuImport.RoomKey(b), mappings) ||
            a.Participants.Any(p => b.Participants.Any(q => Same(DgtuImport.GroupKey(p), DgtuImport.GroupKey(q), mappings) && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup))));
    internal static string[] ConflictKinds(ImportedLesson a, ImportedLesson b, Dictionary<string, ImportMapping> mappings)
    {
        if (a.Date != b.Date || !Overlap(a.StartsAt, a.EndsAt, b.StartsAt, b.EndsAt)) return [];
        var kinds = new List<string>();
        if (Same(DgtuImport.TeacherKey(a), DgtuImport.TeacherKey(b), mappings)) kinds.Add("преподаватель");
        if (Same(DgtuImport.RoomKey(a), DgtuImport.RoomKey(b), mappings)) kinds.Add("аудитория");
        if (a.Participants.Any(p => b.Participants.Any(q => Same(DgtuImport.GroupKey(p), DgtuImport.GroupKey(q), mappings) && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup)))) kinds.Add("группа/подгруппа");
        return kinds.ToArray();
    }
    public static CalculationResult Calculate(ImportDocument document, int version, TimeSlot[]? slots, Dictionary<string, CatalogItem[]> catalog, CancellationToken ct = default)
    {
        if (slots is null || slots.Length is < 1 or > 20 || slots.Any(s => s is null || !Time(s.StartsAt) || !Time(s.EndsAt) || string.CompareOrdinal(s.StartsAt, s.EndsAt) >= 0))
            throw new InvalidDataException("Укажите от 1 до 20 временных интервалов HH:mm; начало раньше окончания.");
        var mappings = DgtuImport.Map(document, catalog).ToDictionary(x => x.Key);
        var uncertainStreams = DgtuImport.Candidates(document).SelectMany(x => x.LessonIds).ToHashSet();
        var placed = new List<ImportedLesson>();
        var unplaced = new List<UnplacedLesson>();
        var byDate = new Dictionary<string, Dictionary<string, List<ImportedLesson>>>();
        foreach (var l in document.Lessons.OrderBy(x => x.Date).ThenByDescending(x => x.Participants.Length).ThenBy(x => x.StartsAt).ThenBy(x => x.Id))
        {
            ct.ThrowIfCancellationRequested();
            string? problem = null;
            var keys = l.Participants.Select(DgtuImport.GroupKey).Concat([DgtuImport.TeacherKey(l), DgtuImport.SubjectKey(l), DgtuImport.RoomKey(l)]).ToArray();
            if (!DgtuImport.ValidTime(l)) problem = "Некорректны дата или время источника.";
            else if (l.Source is { } original && (original.GetProperty("replacement").GetProperty("status").GetString() == "cancelled" ||
                original.GetProperty("teacherIds").ValueKind == JsonValueKind.Array && original.GetProperty("teacherIds").GetArrayLength() > 1 ||
                !l.StreamConfirmed && l.Participants.Select(p => p.SourceGroupId).Distinct().Count() > 1 && original.GetProperty("sharedLesson").GetProperty("status").GetString() != "sourceConfirmed"))
                problem = "Отменённое занятие или несколько преподавателей: исходные данные сохранены, требуется отдельная адаптация перед расчётом.";
            else if (uncertainStreams.Contains(l.Id)) problem = "Сначала подтвердите или уточните возможную общую пару нескольких групп.";
            else if (l.Source is { } kindSource && kindSource.GetProperty("lessonType").GetProperty("code").ValueKind == JsonValueKind.Null &&
                kindSource.GetProperty("lessonType").GetProperty("label").GetString() == l.Kind)
                problem = "Уточните неизвестный вид занятия источника перед расчётом.";
            else if (l.Kind == "Не определён" || string.IsNullOrWhiteSpace(l.Subject) || l.Teacher.Contains(',')) problem = "Уточните вид занятия, дисциплину и полный состав преподавателей.";
            else if (keys.Any(key => !mappings.TryGetValue(key, out var m) || m.CatalogId is null || m.Status == "missing")) problem = "Сначала сопоставьте все группы, преподавателя, дисциплину и аудиторию с Catalog.";
            else
            {
                var teacher = catalog["teachers"].Single(x => x.Id == mappings[DgtuImport.TeacherKey(l)].CatalogId);
                var subject = mappings[DgtuImport.SubjectKey(l)].CatalogId!.Value;
                var room = catalog["rooms"].Single(x => x.Id == mappings[DgtuImport.RoomKey(l)].CatalogId);
                var groups = l.Participants.Select(p => mappings[DgtuImport.GroupKey(p)].CatalogId).Distinct().Select(id => catalog["groups"].Single(x => x.Id == id)).ToArray();
                if (!teacher.SubjectIds.Contains(subject)) problem = "В Catalog не подтверждена связь преподавателя с дисциплиной.";
                else if (room.Capacity is null || groups.Any(g => g.StudentCount is null)) problem = "В Catalog неизвестны вместимость или численность; их нельзя выдумывать.";
                else if (groups.Sum(g => g.StudentCount!.Value) > room.Capacity) problem = "Недостаточно мест для суммарной численности групп; размер подгрупп неизвестен, используется полная группа.";
            }
            if (problem is not null) { unplaced.Add(new(l.Id, problem)); continue; }
            if (!byDate.TryGetValue(l.Date, out var day)) byDate[l.Date] = day = [];
            var resources = l.Participants.Select(p => $"groups:{mappings[DgtuImport.GroupKey(p)].CatalogId}")
                .Concat([$"teachers:{mappings[DgtuImport.TeacherKey(l)].CatalogId}", $"rooms:{mappings[DgtuImport.RoomKey(l)].CatalogId}"])
                .Concat(l.SourceTeacherId > 0 ? [$"source-teacher:{l.SourceTeacherId}"] : Array.Empty<string>()).Distinct().ToArray();
            var neighbours = resources.Where(day.ContainsKey).SelectMany(key => day[key]).DistinctBy(x => x.Id).ToArray();
            var duration = Duration(l);
            // Сначала сохраняем исходное время, если оно входит в заданные интервалы.
            var starts = new List<string>();
            if (slots.Any(s => string.CompareOrdinal(l.StartsAt, s.StartsAt) >= 0 && string.CompareOrdinal(l.EndsAt, s.EndsAt) <= 0)) starts.Add(l.StartsAt);
            starts.AddRange(slots.Where(s => Minute(s.EndsAt) - Minute(s.StartsAt) >= duration).OrderBy(s => s.StartsAt).Select(s => s.StartsAt));
            ImportedLesson? selected = null;
            foreach (var start in starts.Distinct())
            {
                var candidate = l with { StartsAt = start, EndsAt = TimeOnly.ParseExact(start, "HH:mm", CultureInfo.InvariantCulture).AddMinutes(duration).ToString("HH:mm") };
                if (!Unavailable(candidate, document, mappings) && !neighbours.Any(other => Conflicts(candidate, other, mappings))) { selected = candidate; break; }
            }
            if (selected is null) unplaced.Add(new(l.Id, "В заданных интервалах этой даты нет места без пересечений и ограничений доступности. Алгоритм без перебора может не найти существующее решение."));
            else
            {
                placed.Add(selected);
                foreach (var key in resources)
                {
                    if (!day.TryGetValue(key, out var bucket)) day[key] = bucket = [];
                    bucket.Add(selected);
                }
            }
        }
        return new(Guid.NewGuid(), version, slots, placed.OrderBy(x => x.Id).ToArray(), unplaced.ToArray(),
            "Базовый последовательный алгоритм без поиска оптимума. Переставляет время только внутри исходной даты, сохраняет длительность, преподавателя, аудиторию, участников, подгруппы и тип недели. Требует полных сопоставлений, квалификации и вместимости. Оборудование, нормативная нагрузка, повторения и переходы между площадками ещё не моделируются; отсутствие требований в источнике не доказывает, что их нет. Результат сохраняется отдельно и применяется только явно, при размещении всех занятий. Публикация не выполняется.");
    }
}
