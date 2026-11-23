using System.Diagnostics;
using System.Text.Json;

static class DgtuSnapshotChecks
{
    public static void Run(string inputPath, string outputPath, int seconds)
    {
        var input = JsonSerializer.Deserialize<PreparedCalculation>(File.ReadAllText(inputPath), CalculationJobs.Json)
            ?? throw new InvalidDataException("Отсутствует вход расчёта.");
        var clock = Stopwatch.StartNew();
        var calculation = PartitionedCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, solverSeconds: seconds,
            progress: value => Console.WriteLine(JsonSerializer.Serialize(value, CalculationJobs.Json)));
        var elapsedMs = clock.ElapsedMilliseconds;
        var validation = CalculationValidation.Validate(input, calculation.Snapshot.Placed, CancellationToken.None);
        if (validation is not null)
            throw new InvalidDataException(validation);
        var summary = new { budgetSeconds = seconds, elapsedMs, peakWorkingSetMiB = Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576d, 1),
            calculation = calculation.Response };
        File.WriteAllText(outputPath, JsonSerializer.Serialize(summary, CalculationJobs.Json));
    }
}
