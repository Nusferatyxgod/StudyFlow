// Индекс хранит те же ключи, которые использует ScheduleOccupancy.Validate.
// Записи и массивы ключей после добавления не должны изменяться. Один индекс
// принадлежит одному расчёту; одновременная запись из нескольких потоков не поддерживается.
sealed class OccupancyIndex
{
    private sealed class Day
    {
        public Dictionary<(byte Kind, string Key), List<int>> Resources { get; } = [];
        public List<int> Uncertain { get; } = [];
    }

    private readonly List<OccupiedLesson> lessons = [];
    private readonly Dictionary<string, Day> days = new(StringComparer.Ordinal);
    public int Count => lessons.Count;

    public OccupancyIndex(IEnumerable<OccupiedLesson> source) => AddRange(source);

    public void AddRange(IEnumerable<OccupiedLesson> source)
    {
        foreach (var lesson in source) Add(lesson);
    }

    public void Add(OccupiedLesson lesson)
    {
        var ordinal = lessons.Count;
        lessons.Add(lesson);
        if (!days.TryGetValue(lesson.Date, out var day)) days[lesson.Date] = day = new();
        if (lesson.Uncertain) day.Uncertain.Add(ordinal);
        foreach (var key in Keys(lesson).Distinct())
        {
            if (!day.Resources.TryGetValue(key, out var list)) day.Resources[key] = list = [];
            list.Add(ordinal);
        }
    }

    // Надмножество потенциально конфликтующих записей, в исходном порядке.
    // Неоднозначная запись без общего ключа тоже нужна: при пересечении по времени
    // Validate сообщает о неполной проверке. Схлопывать записи по Id/OriginKey нельзя.
    public OccupiedLesson[] Neighbours(OccupiedLesson candidate)
    {
        if (!days.TryGetValue(candidate.Date, out var day)) return [];
        var ordinals = new HashSet<int>();
        void Collect(IEnumerable<int> values)
        {
            foreach (var ordinal in values)
            {
                var other = lessons[ordinal];
                if (string.CompareOrdinal(candidate.StartsAt, other.EndsAt) < 0 &&
                    string.CompareOrdinal(other.StartsAt, candidate.EndsAt) < 0)
                    ordinals.Add(ordinal);
            }
        }
        Collect(day.Uncertain);
        foreach (var key in Keys(candidate).Distinct())
            if (day.Resources.TryGetValue(key, out var values)) Collect(values);
        var ordered = ordinals.ToArray();
        Array.Sort(ordered);
        return ordered.Select(ordinal => lessons[ordinal]).ToArray();
    }

    private static IEnumerable<(byte Kind, string Key)> Keys(OccupiedLesson lesson)
    {
        foreach (var key in lesson.Teachers) yield return (0, key);
        foreach (var key in lesson.Rooms) yield return (1, key);
        foreach (var group in lesson.Groups)
            foreach (var key in group.Keys) yield return (2, key);
    }
}
