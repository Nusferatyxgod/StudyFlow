using System.Text.Json.Serialization;

record CalculationWeekCoverageRow(DateOnly WeekStart, string? Label, int Planned, int Assigned, int Placed, string? Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WeekPlacementDiagnosis? Diagnosis);
record CalculationWorkloadCoverage(int WorkloadId, int SubjectId, string Kind, WorkloadParticipant[] Participants,
    CalculationWeekCoverageRow[] Weeks);

static class CalculationWeekCoverage
{
    internal static CalculationWorkloadCoverage[] Build(PreparedCalculation input, IReadOnlyList<CalculatedLesson> placed,
        IEnumerable<UnplacedWorkload> unplaced, CancellationToken ct)
    {
        var planned = input.Workloads.Where(workload => workload.Input.WeekTargets is { Length: > 0 }).ToArray();
        if (planned.Length == 0) return [];

        var assignedCounts = input.Weeks.ToDictionary(week => (week.WorkloadId, week.Week), week => week.Count);
        var placedCounts = placed.GroupBy(lesson => (lesson.WorkloadId, WorkloadCalculation.WeekStart(lesson.Date)))
            .ToDictionary(group => group.Key, group => group.Count());
        var reasons = unplaced.SelectMany(item => (item.Weeks ?? []).Select(week => (item.WorkloadId, Week: week)))
            .ToDictionary(item => (item.WorkloadId, item.Week.WeekStart), item => item.Week.Reason);

        CalculationWeekDiagnosis? diagnostics = null;
        return planned.Select(workload => new CalculationWorkloadCoverage(workload.Id, workload.Input.SubjectId,
            workload.Input.Kind, workload.Input.Participants, workload.Input.WeekTargets!.Select(target =>
            {
                var key = (workload.Id, target.WeekStart);
                var assigned = assignedCounts.GetValueOrDefault(key);
                var placedCount = placedCounts.GetValueOrDefault(key);
                var diagnosis = assigned + placedCount < target.LessonCount
                    ? (diagnostics ??= new(input, placed)).Check(workload.Input, target.WeekStart, ct) : null;
                return new CalculationWeekCoverageRow(target.WeekStart, CalendarStore.WeekLabel(input.Calendar.Input, target.WeekStart),
                    target.LessonCount, assigned, placedCount, reasons.GetValueOrDefault(key), diagnosis);
            }).ToArray())).ToArray();
    }
}
