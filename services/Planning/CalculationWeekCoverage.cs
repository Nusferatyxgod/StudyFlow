record CalculationWeekCoverageRow(DateOnly WeekStart, string? Label, int Planned, int Assigned, int Placed, string? Reason);
record CalculationWorkloadCoverage(int WorkloadId, int SubjectId, string Kind, WorkloadParticipant[] Participants,
    CalculationWeekCoverageRow[] Weeks);

static class CalculationWeekCoverage
{
    internal static CalculationWorkloadCoverage[] Build(PreparedCalculation input, IEnumerable<CalculatedLesson> placed,
        IEnumerable<UnplacedWorkload> unplaced)
    {
        var planned = input.Workloads.Where(workload => workload.Input.WeekTargets is { Length: > 0 }).ToArray();
        if (planned.Length == 0) return [];

        var assignedCounts = input.Weeks.ToDictionary(week => (week.WorkloadId, week.Week), week => week.Count);
        var placedCounts = placed.GroupBy(lesson => (lesson.WorkloadId, WorkloadCalculation.WeekStart(lesson.Date)))
            .ToDictionary(group => group.Key, group => group.Count());
        var reasons = unplaced.SelectMany(item => (item.Weeks ?? []).Select(week => (item.WorkloadId, Week: week)))
            .ToDictionary(item => (item.WorkloadId, item.Week.WeekStart), item => item.Week.Reason);

        return planned.Select(workload => new CalculationWorkloadCoverage(workload.Id, workload.Input.SubjectId,
            workload.Input.Kind, workload.Input.Participants, workload.Input.WeekTargets!.Select(target =>
            {
                var key = (workload.Id, target.WeekStart);
                return new CalculationWeekCoverageRow(target.WeekStart, CalendarStore.WeekLabel(input.Calendar.Input, target.WeekStart),
                    target.LessonCount, assignedCounts.GetValueOrDefault(key), placedCounts.GetValueOrDefault(key),
                    reasons.GetValueOrDefault(key));
            }).ToArray())).ToArray();
    }
}
