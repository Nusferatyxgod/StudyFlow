import type { WeekMapGroup, WeekMapIssue, WeekMapLesson } from './CalculationWeekMap'

type Participant = { groupId: number }
type Lesson = { workloadId: number; number: number; subjectId: number; teacherId: number; roomId: number; participants: readonly Participant[]; kind: string; date: string; startsAt: string; endsAt: string; capacityUnchecked?: boolean }
type Issue = { workloadId: number; count: number; reason: string; weeks?: readonly { weekStart: string; count: number; reason: string }[] | null }
type Workload = { id: number; input: { subjectId: number; kind: string; participants: readonly Participant[] } }
type Key = 'groups' | 'subjects' | 'teachers' | 'rooms'
export type MapCatalog = Record<Key, readonly { id: number; name: string }[]>

type GroupRows = { summary: WeekMapGroup; lessons: WeekMapLesson[]; issues: WeekMapIssue[] }

export function buildCalculationMap(
  placed: readonly Lesson[], unplaced: readonly Issue[], workload: readonly Workload[], catalog: MapCatalog,
) {
  const names = Object.fromEntries((['groups','subjects','teachers','rooms'] as const).map(key =>
    [key, new Map(catalog[key].map(item => [item.id, item.name]))])) as Record<Key, Map<number, string>>
  const name = (key: Key, id: number) => names[key].get(id) || `Запись №${id}`
  const byWorkload = new Map(workload.map(item => [item.id, item.input]))
  const byGroup = new Map<number, GroupRows>()
  let issuesWithoutGroup = 0

  function group(id: number) {
    const previous = byGroup.get(id)
    if (previous) return previous
    const next: GroupRows = { summary: { id, name: name('groups', id), placed: 0, remaining: 0, unplaced: 0 }, lessons: [], issues: [] }
    byGroup.set(id, next)
    return next
  }

  for (const lesson of placed) {
    const row: WeekMapLesson = {
      key: `proposed-${lesson.workloadId}-${lesson.number}`, date: lesson.date,
      startsAt: lesson.startsAt, endsAt: lesson.endsAt, subject: name('subjects', lesson.subjectId),
      teacher: name('teachers', lesson.teacherId), room: name('rooms', lesson.roomId),
      kind: lesson.kind, capacityUnchecked: lesson.capacityUnchecked, source: 'proposed',
    }
    for (const id of new Set(lesson.participants.map(participant => participant.groupId))) {
      const current = group(id)
      current.lessons.push(row)
      current.summary.placed++
      if (lesson.capacityUnchecked) current.summary.hasIssue = true
    }
  }

  for (const issue of unplaced) {
    const input = byWorkload.get(issue.workloadId)
    if (!input?.participants.length) { issuesWithoutGroup += issue.count; continue }
    const subject = [name('subjects', input.subjectId), input.kind].filter(Boolean).join(' · ')
    const details: WeekMapIssue[] = []
    let explained = 0
    for (const week of issue.weeks ?? []) {
      const count = Math.min(week.count, issue.count - explained)
      if (count < 1) continue
      explained += count
      details.push({ key: `missing-${issue.workloadId}-${week.weekStart}`, subject, count, reason: week.reason || issue.reason, weekStart: week.weekStart })
    }
    if (explained < issue.count) details.push({ key: `missing-${issue.workloadId}-period`, subject, count: issue.count - explained, reason: issue.reason })
    for (const id of new Set(input.participants.map(participant => participant.groupId))) {
      const current = group(id)
      current.issues.push(...details)
      current.summary.remaining += issue.count
      current.summary.unplaced = current.summary.remaining
      current.summary.hasIssue = true
    }
  }
  const groups = [...byGroup.values()].map(item => item.summary)
    .sort((a,b) => a.name.localeCompare(b.name, 'ru', { numeric: true }) || a.id-b.id)
  return { groups, byGroup, issuesWithoutGroup }
}
