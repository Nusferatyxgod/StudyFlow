if (args is ["--dgtu-snapshot", var inputPath, var outputPath, var seconds])
{
    DgtuSnapshotChecks.Run(inputPath, outputPath, int.Parse(seconds));
    return;
}

if (args.Contains("--partition-scale"))
{
    PartitionedScaleChecks.Run();
    return;
}
if (args.Contains("--job-store"))
{
    await CalculationJobChecks.Store(Environment.GetEnvironmentVariable("JOB_TEST_DATABASE") ?? throw new Exception("JOB_TEST_DATABASE is required"));
    return;
}
RoomTypePreferenceChecks.Run();
OccupancyIndexChecks.Run();
CalculationValidationChecks.Run();
WeekDiagnosisChecks.Run();
PartitionedCalculationChecks.Run();
CalculationJobChecks.Pure();
// Независимый полный перебор маленьких синтетических задач для проверки CP-SAT.
var random = new Random(17041);
var monday = new DateOnly(2028, 3, 6);
var tuesday = monday.AddDays(1);
var slots = new[] { (monday, new TimeOnly(9, 0), new TimeOnly(10, 30)), (monday, new TimeOnly(10, 45), new TimeOnly(12, 15)), (monday, new TimeOnly(13, 0), new TimeOnly(14, 30)), (tuesday, new TimeOnly(9, 0), new TimeOnly(10, 30)) };
var calendar = new CalendarInput("Тест", monday, tuesday, [], []);
var data = new Dictionary<string, CatalogItem[]> {
    ["subjects"] = [new(1, "Предмет", null, null, [], [])],
    ["groups"] = [new(1, "Группа 1", null, 20, [], []), new(2, "Группа 2", null, 15, [], [])],
    ["teachers"] = [new(1, "Преподаватель 1", null, null, [], [1]), new(2, "Преподаватель 2", null, null, [], [1])],
    ["rooms"] = [new(1, "Аудитория 1", 50, null, [], []), new(2, "Аудитория 2", 50, null, [], [])],
    ["equipment"] = []
};
var comparisons = 0;
for (var test = 0; test < 80; test++)
{
    var workloads = new List<WorkloadItem>();
    var doubleWorkload = random.Next(1, 4);
    for (var i = 1; i <= 3; i++)
    {
        var group = random.Next(1, 3);
        var participants = new List<WorkloadParticipant> { new(group, random.Next(0, 3)) };
        if (random.Next(5) == 0) participants.Add(new(3 - group, random.Next(0, 3)));
        var teachers = random.Next(3) switch { 0 => new[] { 1 }, 1 => new[] { 2 }, _ => new[] { 1, 2 } };
        workloads.Add(new(i, 1, new("Практика", 1, participants.ToArray(), teachers, monday, tuesday, i == doubleWorkload ? 2 : 1, 90, [], random.Next(2) + 1)));
    }
    var external = new List<OccupiedLesson>();
    if (test % 3 == 0)
        external.Add(new("Внешнее занятие", 1, monday.ToString("yyyy-MM-dd"), "09:00", "10:30", [new(["groups:id:1"], 1)], ["teachers:id:1"], ["rooms:id:1"]));
    if (test % 6 == 0)
        external.Add(new("Внешнее занятие", 2, monday.ToString("yyyy-MM-dd"), "13:00", "14:30", [new(["groups:id:1"], 2)], ["teachers:id:2"], ["rooms:id:2"]));
    var blocks = new List<UnavailabilityItem>();
    if (test % 4 == 0) blocks.Add(new(1, 1, new("teachers", 1, monday, new(9, 0), new(10, 30), "Тест")));
    if (test % 5 == 0) blocks.Add(new(2, 1, new("rooms", 2, monday, new(13, 0), new(14, 30), "Тест")));
    if (test % 7 == 0) blocks.Add(new(3, 1, new("groups", 2, tuesday, new(9, 0), new(10, 30), "Тест", Subgroup: 2)));
    var priorDays = new HashSet<(int WorkloadId, DateOnly Date)>();
    if (test % 2 == 0) priorDays.Add((random.Next(1, 4), monday));
    var priorGroupDays = new HashSet<(int GroupId, DateOnly Date)>();
    if (external.Count > 0) priorGroupDays.Add((1, monday));
    if (test % 5 == 0) priorGroupDays.Add((2, tuesday));
    var spread = test % 2 == 0;
    var groupSpread = test % 4 >= 2;
    var minimizeGaps = test % 3 == 0;
    var preferEarlier = test % 5 < 3;
    var fixedGroupSlots = GroupGapEvaluation.Prepare(slots, external, workloads.SelectMany(w => w.Input.Participants), CancellationToken.None);
    var options = workloads.Select(w => slots.SelectMany(slot => w.Input.TeacherIds.SelectMany(teacher => new[] { 1, 2 }.Select(room => new Choice(w.Id, slot.Item1, slot.Item2, slot.Item3, teacher, room, w.Input.Participants))))
        .Where(c => !external.Any(e => ExternalConflict(c, e)) && !blocks.Any(b => Blocked(c, b.Input))).ToArray()).ToArray();
    var demands = workloads.SelectMany((w, i) => Enumerable.Repeat(options[i], w.Input.LessonCount)).ToArray();
    long best = long.MinValue;
    var selected = new List<Choice>();
    void Search(int index)
    {
        if (index == demands.Length)
        {
            var score = (selected.Count * 1000000L + (spread ? selected.Select(c => (c.WorkloadId, c.Date)).Distinct().Count(key => !priorDays.Contains(key)) : 0) + (groupSpread ? selected.SelectMany(c => c.Participants.Select(p => (p.GroupId, c.Date))).Distinct().Count(key => !priorGroupDays.Contains(key)) : 0) - (minimizeGaps ? CountGaps(selected, slots, external, workloads) : 0)) * 10000 - (preferEarlier ? selected.Sum(c => c.Start.Hour * 60 + c.Start.Minute) : 0);
            best = Math.Max(best, score);
            return;
        }
        Search(index + 1);
        foreach (var candidate in demands[index])
        {
            if (selected.Any(other => Conflict(candidate, other)) || selected.Count(c => c.WorkloadId == candidate.WorkloadId) >= workloads[candidate.WorkloadId - 1].Input.MaxPerWeek) continue;
            selected.Add(candidate);
            Search(index + 1);
            selected.RemoveAt(selected.Count - 1);
        }
    }
    Search(0);
    var result = BoundedScheduleSearch.Find(workloads.ToArray(), [], slots, calendar, data, external.ToLookup(e => e.Date), blocks, [], priorDays, priorGroupDays, fixedGroupSlots, spread, groupSpread, minimizeGaps, CancellationToken.None, preferEarlier: preferEarlier);
    if (result.LimitReached) throw new Exception($"Тест {test}: решатель достиг предела на маленькой задаче.");
    if (result.Found && (result.Diagnostics.Outcome != "optimal" || result.Diagnostics.CandidatesChecked < result.Diagnostics.CandidatesAccepted || result.Diagnostics.CandidatesAccepted < result.Lessons.Length))
        throw new Exception($"Тест {test}: неверная диагностика поиска.");
    var actual = result.Lessons.Select(l => new Choice(l.WorkloadId, l.Date, l.StartsAt, l.EndsAt, l.TeacherId, l.RoomId, l.Participants)).ToArray();
    var scoreActual = (actual.Length * 1000000L + (spread ? actual.Select(c => (c.WorkloadId, c.Date)).Distinct().Count(key => !priorDays.Contains(key)) : 0) + (groupSpread ? actual.SelectMany(c => c.Participants.Select(p => (p.GroupId, c.Date))).Distinct().Count(key => !priorGroupDays.Contains(key)) : 0) - (minimizeGaps ? CountGaps(actual, slots, external, workloads) : 0)) * 10000 - (preferEarlier ? actual.Sum(c => c.Start.Hour * 60 + c.Start.Minute) : 0);
    if (scoreActual != best) throw new Exception($"Тест {test}: оценка CP-SAT {scoreActual}, полный перебор {best}.");
    if (actual.GroupBy(c => c.WorkloadId).Any(g => g.Count() > workloads[g.Key - 1].Input.LessonCount || g.Count() > workloads[g.Key - 1].Input.MaxPerWeek) || actual.Any(c => !options[c.WorkloadId - 1].Contains(c)) ||
        actual.SelectMany((one, i) => actual.Skip(i + 1).Select(two => (one, two))).Any(p => Conflict(p.one, p.two)))
        throw new Exception($"Тест {test}: ответ содержит недопустимый вариант или пересечение.");
    comparisons++;
}
// Неизвестная вместимость допускается только в предварительном режиме; известная недостаточность исключается.
var oneSlot = new[] { slots[0] };
var provisionalData = data.ToDictionary(pair => pair.Key, pair => pair.Value);
provisionalData["rooms"] = [new(10, "Проверенная", 50, null, [], []), new(11, "Неизвестная", null, null, [], [])];
var provisionalA = new WorkloadItem(201, 1, new("Практика", 1, [new(1, 0)], [1], monday, monday, 1, 90, []));
var provisionalB = new WorkloadItem(202, 1, new("Практика", 1, [new(2, 0)], [2], monday, monday, 1, 90, []));
BoundedSearchResult CheckCapacity(WorkloadItem[] ws, Dictionary<string, CatalogItem[]> catalogue, bool allow)
    => BoundedScheduleSearch.Find(ws, [], oneSlot, calendar, catalogue, Array.Empty<OccupiedLesson>().ToLookup(x => x.Date), [], [], [], [], new([], []), false, false, false, CancellationToken.None, allowUnverifiedCapacity: allow);
var verifiedPreferred = CheckCapacity([provisionalA], provisionalData, true);
if (!verifiedPreferred.Found || verifiedPreferred.Lessons.Single().RoomId != 10 || verifiedPreferred.Lessons.Single().CapacityUnchecked)
    throw new Exception("При равном числе пар решатель должен предпочесть проверенную вместимость.");
var competingSlots = new[] { slots[0], slots[2] };
var roomBlocks = new[] { new UnavailabilityItem(91, 1, new("rooms", 10, monday, new(9, 0), new(10, 30), "Тест")), new UnavailabilityItem(92, 1, new("rooms", 11, monday, new(13, 0), new(14, 30), "Тест")) };
var checkedBeforeEarly = BoundedScheduleSearch.Find([provisionalA], [], competingSlots, calendar, provisionalData, Array.Empty<OccupiedLesson>().ToLookup(x => x.Date), roomBlocks, [], [], [], new([], []), false, false, false, CancellationToken.None, preferEarlier: true, allowUnverifiedCapacity: true);
if (!checkedBeforeEarly.Found || checkedBeforeEarly.Lessons.Single().RoomId != 10 || checkedBeforeEarly.Lessons.Single().StartsAt != new TimeOnly(13, 0))
    throw new Exception("Проверенная вместимость должна иметь приоритет над более ранней непроверенной парой.");
var twoWithUnknown = CheckCapacity([provisionalA, provisionalB], provisionalData, true);
if (!twoWithUnknown.Found || twoWithUnknown.Lessons.Length != 2 || twoWithUnknown.Lessons.Count(x => x.CapacityUnchecked) != 1 || twoWithUnknown.Warnings.Length == 0)
    throw new Exception("Дополнительная предварительная пара важнее числа непроверенных, но должна быть явно отмечена.");
provisionalData["groups"] = [data["groups"][0], new(2, "Размер неизвестен", null, null, [], [])];
provisionalData["rooms"] = [new(10, "Тесная", 10, null, [], []), new(11, "Неизвестная", null, null, [], [])];
var mixedGroup = provisionalA with { Input = provisionalA.Input with { Participants = [new(1, 0), new(2, 0)] } };
if (CheckCapacity([mixedGroup], provisionalData, false).Found) throw new Exception("Строгий режим не должен размещать группу неизвестной численности.");
var unknownSize = CheckCapacity([mixedGroup], provisionalData, true);
if (!unknownSize.Found || unknownSize.Lessons.Single().RoomId != 11 || !unknownSize.Lessons.Single().CapacityUnchecked)
    throw new Exception("Известная часть группы не помещается в тесной аудитории; неопределённая вместимость должна быть отмечена.");
// Много аудиторий не должны расходовать лимит, когда преподаватель уже занят.
var longSlots = Enumerable.Range(0, 600).Select(i => (monday.AddDays(i), new TimeOnly(9, 0), new TimeOnly(10, 30))).ToArray();
var longCalendar = new CalendarInput("Проверка занятости", monday, monday.AddDays(599), [], []);
var longData = data.ToDictionary(pair => pair.Key, pair => pair.Value);
longData["rooms"] = Enumerable.Range(1, 65).Select(i => new CatalogItem(i, $"Аудитория {i}", 50, null, [], [])).ToArray();
var longWork = new WorkloadItem(20, 1, new("Практика", 1, [new(1, 0)], [1], monday, monday.AddDays(599), 1, 90, []));
var busy = longSlots.Select((slot, i) => new OccupiedLesson("Другой черновик", i + 1, slot.Item1.ToString("yyyy-MM-dd"), "09:00", "10:30", [new(["groups:id:2"], 0)], ["teachers:id:1"], ["rooms:id:1"])).ToArray();
BoundedSearchResult CheckLong(OccupiedLesson[] external)
{
    var context = GroupGapEvaluation.Prepare(longSlots, external, longWork.Input.Participants, CancellationToken.None);
    return BoundedScheduleSearch.Find([longWork], [], longSlots, longCalendar, longData, external.ToLookup(x => x.Date), [], [], [], [], context, false, false, false, CancellationToken.None);
}
var allBusy = CheckLong(busy);
if (allBusy.Found || allBusy.LimitReached || allBusy.Diagnostics.Outcome != "no_candidates" || allBusy.Diagnostics.EarlyChecks != 600 || allBusy.Diagnostics.CandidatesChecked != 0)
    throw new Exception("Занятый преподаватель должен отсекаться до перебора аудиторий.");
var oneFree = CheckLong(busy[..^1]);
if (!oneFree.Found || oneFree.LimitReached || oneFree.Lessons.Length != 1 || oneFree.Lessons[0].Date != monday.AddDays(599) || oneFree.Diagnostics.CandidatesChecked != 65)
    throw new Exception("После отсева занятых интервалов оставшийся свободный вариант должен быть найден.");
// При остановке первого прохода сохранить найденное и посчитать весь остаток.
var limitInput = new WorkloadInput("Практика", 1, [new(1, 0)], [1], monday, tuesday, 3, 90, []);
var limitWorkloads = new[] { new WorkloadItem(11, 1, limitInput), new WorkloadItem(12, 1, limitInput with { LessonCount = 2 }), new WorkloadItem(13, 1, limitInput with { LessonCount = 1 }) };
var limitLesson = new CalculatedLesson(11, 1, 1, "Практика", [new(1, 0)], 1, 1, monday, new(9, 0), new(10, 30), []);
var leftovers = WorkloadCalculation.UnplacedAfterLimit(limitWorkloads, new() { [11] = 1, [13] = 1 }, [limitLesson], [new(12, 2, "Известная причина")]);
if (leftovers.Count != 2 || leftovers[0].WorkloadId != 11 || leftovers[0].Count != 1 || !leftovers[0].Reason.Contains("не полностью") || leftovers[1] != new UnplacedWorkload(12, 2, "Известная причина"))
    throw new Exception("При остановке поиска неверно рассчитан остаток нагрузки или потеряна известная причина.");
FactoredSearchChecks.Run();
Console.WriteLine($"CP-SAT и независимый полный перебор совпали: {comparisons} синтетических задач.");

static int CountGaps(IEnumerable<Choice> choices, (DateOnly Date, TimeOnly Start, TimeOnly End)[] slots, IEnumerable<OccupiedLesson> external, IEnumerable<WorkloadItem> workloads)
{
    var chosen = choices.ToArray();
    var result = 0;
    foreach (var group in workloads.SelectMany(w => w.Input.Participants).Select(p => p.GroupId).Distinct())
    {
        var subgroups = workloads.SelectMany(w => w.Input.Participants).Where(p => p.GroupId == group && p.Subgroup > 0).Select(p => p.Subgroup)
            .Concat(external.SelectMany(e => e.Groups).Where(g => g.Subgroup > 0 && g.Keys.Contains($"groups:id:{group}")).Select(g => g.Subgroup)).Distinct().ToArray();
        if (subgroups.Length == 0) subgroups = [0];
        foreach (var subgroup in subgroups)
        foreach (var day in slots.Select(s => s.Date).Distinct())
        {
            var daySlots = slots.Where(s => s.Date == day).OrderBy(s => s.Start).ToArray();
            var busy = daySlots.Select(slot => chosen.Any(c => c.Date == day && c.Start < slot.End && slot.Start < c.End && c.Participants.Any(p => p.GroupId == group && (p.Subgroup == 0 || p.Subgroup == subgroup))) ||
                external.Any(e => e.Date == day.ToString("yyyy-MM-dd") && string.CompareOrdinal(e.StartsAt, slot.End.ToString("HH:mm")) < 0 && string.CompareOrdinal(slot.Start.ToString("HH:mm"), e.EndsAt) < 0 && e.Groups.Any(g => g.Keys.Contains($"groups:id:{group}") && (g.Subgroup == 0 || g.Subgroup == subgroup)))).ToArray();
            var indices = Enumerable.Range(0, busy.Length).Where(i => busy[i]).ToArray();
            if (indices.Length > 1) result += indices[^1] - indices[0] + 1 - indices.Length;
        }
    }
    return result;
}
static bool Conflict(Choice a, Choice b) => a.Date == b.Date && a.Start < b.End && b.Start < a.End &&
    (a.Teacher == b.Teacher || a.Room == b.Room || a.Participants.Any(p => b.Participants.Any(q => p.GroupId == q.GroupId && (p.Subgroup == 0 || q.Subgroup == 0 || p.Subgroup == q.Subgroup))));
static bool Blocked(Choice c, ResourceUnavailability b) => c.Date == b.Date && c.Start < b.EndsAt && b.StartsAt < c.End &&
    (b.Kind == "teachers" && c.Teacher == b.ResourceId || b.Kind == "rooms" && c.Room == b.ResourceId ||
     b.Kind == "groups" && c.Participants.Any(p => p.GroupId == b.ResourceId && (p.Subgroup == 0 || b.Subgroup == 0 || p.Subgroup == b.Subgroup)));
static bool ExternalConflict(Choice c, OccupiedLesson e) => c.Date.ToString("yyyy-MM-dd") == e.Date && string.CompareOrdinal(c.Start.ToString("HH:mm"), e.EndsAt) < 0 && string.CompareOrdinal(e.StartsAt, c.End.ToString("HH:mm")) < 0 &&
    (e.Teachers.Contains($"teachers:id:{c.Teacher}") || e.Rooms.Contains($"rooms:id:{c.Room}") || c.Participants.Any(p => e.Groups.Any(g => g.Keys.Contains($"groups:id:{p.GroupId}") && (p.Subgroup == 0 || g.Subgroup == 0 || p.Subgroup == g.Subgroup))));
record Choice(int WorkloadId, DateOnly Date, TimeOnly Start, TimeOnly End, int Teacher, int Room, WorkloadParticipant[] Participants);
