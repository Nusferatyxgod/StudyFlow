import { useEffect, useMemo, useState } from 'react'
import { api } from './api'
import { mondayOf } from './academicWeek'
import CalculationWeekMap from './CalculationWeekMap'
import type { WeekMapLesson } from './CalculationWeekMap'
import { buildCalculationMap } from './calculationMapData'
import type { MapCatalog } from './calculationMapData'
import type { Result } from './WorkloadCalculationPanel'

type PublishedLesson = { id: number; day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; kind?: string; replacementStatus?: string }
type PublicPage = { total: number; lessons: PublishedLesson[] }
type Overlay = { key: string; state: 'ready' | 'partial' | 'unavailable'; lessons: WeekMapLesson[] }
type Workload = Parameters<typeof buildCalculationMap>[2]
const noLessons: WeekMapLesson[] = []
const pageSize = 50
const maxPages = 4

function dateAfter(start: string, days: number) {
  const date = new Date(start + 'T00:00:00Z')
  date.setUTCDate(date.getUTCDate() + days)
  return date.toISOString().slice(0, 10)
}

export default function CalculationResultMap({ result, workload, catalog, initialDate }: { result: Result; workload: Workload; catalog: MapCatalog; initialDate?: string }) {
  const map = useMemo(() => buildCalculationMap(result.placed, result.unplaced, workload, catalog), [result, workload, catalog])
  const [picked, setPicked] = useState(0)
  const [pickedWeek, setPickedWeek] = useState('')
  const [overlay, setOverlay] = useState<Overlay | null>(null)
  const groupId = map.byGroup.has(picked) ? picked : map.groups.find(g => g.hasIssue)?.id ?? map.groups[0]?.id ?? 0
  const group = map.byGroup.get(groupId)
  const groupName = group?.summary.name
  const weekStarts = useMemo(() => {
    const dates = [...(group?.lessons.map(lesson => lesson.date) ?? []), ...(group?.issues.flatMap(issue => issue.weekStart ? [issue.weekStart] : []) ?? [])]
    const iso = dates.filter(date => /^\d{4}-\d{2}-\d{2}$/.test(date))
    if (iso.length === 0 && initialDate && /^\d{4}-\d{2}-\d{2}$/.test(initialDate)) iso.push(initialDate)
    return [...new Set(iso.map(date => mondayOf(date)).filter(date => Number.isFinite(date.getTime())).map(date => date.toISOString().slice(0, 10)))].sort()
  }, [group, initialDate])
  const requestKey = groupId && groupName && weekStarts.includes(pickedWeek) ? `${groupId}:${groupName}:${pickedWeek}` : ''
  useEffect(() => {
    if (!requestKey || !groupName || !pickedWeek) return
    const controller = new AbortController()
    const signal = controller.signal
    const params = new URLSearchParams({ kind: 'groups', resource: groupName, from: pickedWeek, to: dateAfter(pickedWeek, 6), page: '1' })
    function read(page: number) {
      const query = new URLSearchParams(params)
      query.set('page', String(page))
      return api<PublicPage>('/api/public/search?' + query, { signal })
    }
    async function load() {
      try {
        const first = await read(1)
        const count = Math.min(maxPages, Math.max(1, Math.ceil(first.total / pageSize)))
        const rest = await Promise.all(Array.from({ length: count - 1 }, (_, index) => read(index + 2)))
        if (signal.aborted) return
        const seen = new Set<number>()
        const lessons = [first, ...rest].flatMap(page => page.lessons).flatMap((lesson): WeekMapLesson[] => {
          if (seen.has(lesson.id) || lesson.replacementStatus === 'cancelled') return []
          seen.add(lesson.id)
          return [{ key: `published-${lesson.id}`, date: lesson.day, startsAt: lesson.startsAt, endsAt: lesson.endsAt,
            subject: lesson.subject || 'Дисциплина не указана', teacher: lesson.teacher || 'Преподаватель не указан',
            room: lesson.room || 'Аудитория не указана', kind: lesson.kind, source: 'existing' }]
        })
        setOverlay({ key: requestKey, state: first.total > maxPages * pageSize ? 'partial' : 'ready', lessons })
      } catch {
        if (!signal.aborted) setOverlay({ key: requestKey, state: 'unavailable', lessons: [] })
      }
    }
    void load()
    return () => controller.abort()
  }, [groupName, pickedWeek, requestKey])
  const current = requestKey && overlay?.key === requestKey ? overlay : undefined
  const existing = current?.lessons ?? noLessons
  const lessons = useMemo(() => [...(group?.lessons ?? noLessons), ...existing], [group, existing])
  return <>
    {map.issuesWithoutGroup > 0 && <p role="note">Занятий без доступной привязки к группе: {map.issuesWithoutGroup}. Причины ниже, в списке неразмещённых.</p>}
    <CalculationWeekMap groups={map.groups} groupId={groupId} onGroupChange={setPicked}
      lessons={lessons} issues={group?.issues ?? []} weekStarts={weekStarts} onWeekChange={setPickedWeek}
      overlayStatus={current?.state === 'ready' ? undefined : current?.state ?? (requestKey ? 'loading' : undefined)} />
  </>
}
