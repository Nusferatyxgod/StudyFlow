using System.Diagnostics;
using System.Text.Json;

static class PartitionedScaleChecks
{
    public static void Run()
    {
        foreach (var count in new[] { 1000, 10000 })
        {
            // Пересекающиеся даты, отдельный ресурсный комплект на нагрузку.
            // Связанные ресурсы и перестановки проверяются отдельными регрессиями.
            var day = new DateOnly(2040, 9, 3);
            var workloadCount = count / 10;
            var ids = Enumerable.Range(1, workloadCount).ToArray();
            var slots = Enumerable.Range(0, 10).Select(i => new CalculationSlot(day.AddDays(i), new(9, 0), new(10, 30))).ToArray();
            var data = new Dictionary<string, CatalogItem[]> {
                ["subjects"] = [new(1, "Синтетическая дисциплина", null, null, [], [])],
                ["groups"] = ids.Select(i => new CatalogItem(i, $"Группа {i}", null, 20, [], [])).ToArray(),
                ["teachers"] = ids.Select(i => new CatalogItem(i, $"Преподаватель {i}", null, null, [], [1])).ToArray(),
                ["equipment"] = ids.Select(i => new CatalogItem(i, $"Комплект {i}", null, null, [], [])).ToArray(),
                ["rooms"] = ids.Select(i => new CatalogItem(i, $"Аудитория {i}", 30, null, [i], [])).ToArray()
            };
            var input = new PreparedCalculation(new(1, ids),
                new(1, 1, new("Синтетический период", day, day.AddDays(9), Enumerable.Range(1, 7).Select(d => new CalendarSlot(d, new(9, 0), new(10, 30))).ToArray(), [])),
                ids.Select(i => new WorkloadItem(i, 1, new("Практика", 1, [new(i, 0)], [i], day, day.AddDays(9), 10, 90, [i]))).ToArray(),
                data, [], [], [], slots, [], []);
            var watch = Stopwatch.StartNew();
            var checkpointCount = 0;
            var result = PartitionedCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, solverSeconds: 120,
                checkpoint: _ => checkpointCount++);
            watch.Stop();
            if (result.Snapshot.Placed.Length != count || result.Snapshot.Unplaced.Length != 0)
                throw new Exception($"Масштаб {count}: получено {result.Snapshot.Placed.Length} пар.");
            var validation = CalculationValidation.Validate(input, result.Snapshot.Placed, CancellationToken.None);
            if (validation is not null) throw new Exception(validation);
            // Независимая точная проверка для конструкции стенда.
            foreach (var group in result.Snapshot.Placed.GroupBy(l => l.WorkloadId))
            {
                if (group.Count() != 10 || group.Select(l => l.Date).Distinct().Count() != 10 ||
                    !group.Select(l => l.Number).Order().SequenceEqual(Enumerable.Range(1, 10)) ||
                    group.Any(l => l.RoomId != group.Key || l.TeacherId != group.Key || l.Participants.Single().GroupId != group.Key))
                    throw new Exception("Нарушена независимая проверка синтетического набора.");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { synthetic = true, lessons = count, workloads = workloadCount,
                seconds = Math.Round(watch.Elapsed.TotalSeconds, 3), peakWorkingSetMiB = Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576d, 1),
                checkpoints = checkpointCount, independentValidation = "passed", sharedResourceBenchmark = false }));
        }
    }
}
