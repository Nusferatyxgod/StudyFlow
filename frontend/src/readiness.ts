export type CatalogTarget = { kind: 'groups' | 'rooms' | 'subjects'; entryIds?: number[] | null }
export type ReadinessIssue = { code: string; message: string; blocking: boolean; weekStart?: string | null; catalogTarget?: CatalogTarget | null }
export type ReadinessWorkload = { workloadId: number; subjectId: number; remaining: number; issues: ReadinessIssue[] }
export type Readiness = {
  checkedWorkloads: number
  pairsToSchedule: number
  blockedWorkloads: number
  workloadsWithIssues: ReadinessWorkload[]
}

export const catalogAction = { groups: 'Уточнить численность групп', rooms: 'Открыть аудитории', subjects: 'Открыть закрепления преподавателей' }
export const isCalendarIssue = (code: string) => code === 'calendar_slots' || code === 'week_slots'

type AffectedWorkload = { id: number; subjectId: number; message: string }
export type ReadinessCause = { key: string; issue: ReadinessIssue; target?: CatalogTarget; affected: AffectedWorkload[] }

export function groupByCause(workloads: ReadinessWorkload[]): ReadinessCause[] {
  const causes = new Map<string, ReadinessCause>()
  for (const workload of workloads) {
    for (const issue of workload.issues) {
      const target = issue.catalogTarget
      // Численность правится отдельно для каждой группы. При подборе аудиторий достаточно одной из подходящих.
      const targets = target?.kind === 'groups' && target.entryIds?.length
        ? target.entryIds.map(id => ({ kind: target.kind, entryIds: [id] }))
        : [target ?? undefined]
      for (const action of targets) {
        const ids = [...(action?.entryIds ?? [])].sort((a, b) => a - b)
        const key = JSON.stringify([issue.code, issue.blocking, issue.weekStart, action?.kind, ids])
        let cause = causes.get(key)
        if (!cause) {
          cause = { key, issue, target: action, affected: [] }
          causes.set(key, cause)
        }
        cause.affected.push({ id: workload.workloadId, subjectId: workload.subjectId, message: issue.message })
      }
    }
  }
  return [...causes.values()].sort((a, b) => Number(b.issue.blocking) - Number(a.issue.blocking)
    || b.affected.length - a.affected.length || a.key.localeCompare(b.key))
}
