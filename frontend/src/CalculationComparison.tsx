import { useId, useMemo, useState } from 'react'
import { api, errorMessage } from './api'
import { mondayOf } from './academicWeek'
import type { Result } from './WorkloadCalculationPanel'
import type { Data } from './CatalogPanel'

export type CalculationBaseline = Pick<Result, 'placed' | 'unplaced' | 'quality'>
type Lesson = Result['placed'][number]
type Change = { kind: 'added' | 'removed'; lesson: Lesson }
type WeekTotals = { placed: number; remaining: number }

function lessonKey(lesson: Lesson) {
  return JSON.stringify([
    lesson.workloadId, lesson.subjectId, lesson.kind, lesson.date, lesson.startsAt, lesson.endsAt, lesson.teacherId, lesson.roomId,
    lesson.participants.map(p => [p.groupId, p.subgroup]).sort((a, b) => a[0] - b[0] || a[1] - b[1]),
  ])
}

function totals(result: CalculationBaseline) {
  const weeks = new Map<string, WeekTotals>()
  function week(start: string) {
    const existing = weeks.get(start)
    if (existing) return existing
    const created = { placed: 0, remaining: 0 }
    weeks.set(start, created)
    return created
  }
  let remaining = 0
  let withoutWeek = 0
  for (const lesson of result.placed) week(mondayOf(lesson.date).toISOString().slice(0, 10)).placed++
  for (const item of result.unplaced) {
    remaining += item.count
    withoutWeek += item.count
    for (const missing of item.weeks ?? []) {
      week(missing.weekStart).remaining += missing.count
      withoutWeek -= missing.count
    }
  }
  return { weeks, remaining, withoutWeek }
}

function compare(before: CalculationBaseline, after: CalculationBaseline) {
  const previous = new Map<string, Lesson[]>()
  for (const lesson of before.placed) {
    const key = lessonKey(lesson)
    const entries = previous.get(key) ?? []
    entries.push(lesson)
    previous.set(key, entries)
  }
  const changes: Change[] = []
  for (const lesson of after.placed) {
    if (!previous.get(lessonKey(lesson))?.pop()) changes.push({ kind: 'added', lesson })
  }
  for (const lessons of previous.values())
    for (const lesson of lessons) changes.push({ kind: 'removed', lesson })
  changes.sort((a, b) => a.lesson.date.localeCompare(b.lesson.date) ||
    a.lesson.startsAt.localeCompare(b.lesson.startsAt) || a.lesson.workloadId - b.lesson.workloadId)

  const old = totals(before)
  const current = totals(after)
  const changedWeeks = new Set(changes.map(({ lesson }) => mondayOf(lesson.date).toISOString().slice(0, 10)))
  const rows = [...new Set([...old.weeks.keys(), ...current.weeks.keys()])].sort().map(week => ({
    week, before: old.weeks.get(week) ?? { placed: 0, remaining: 0 }, after: current.weeks.get(week) ?? { placed: 0, remaining: 0 },
  })).filter(row => changedWeeks.has(row.week) || row.before.placed !== row.after.placed || row.before.remaining !== row.after.remaining)
  return { changes, rows, old, current }
}

export default function CalculationComparison({ original, jobId, token, current, name, title = 'Сравнение с исходным расчётом' }: {
  original?: CalculationBaseline; jobId?: string; token: string; current: Result; name: (kind: keyof Data, id: number) => string; title?: string
}) {
  const titleId = useId()
  const [loaded, setLoaded] = useState<CalculationBaseline | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [selectedWeek, setSelectedWeek] = useState('')
  const [page, setPage] = useState(1)
  const baseline = original ?? loaded
  const difference = useMemo(() => baseline ? compare(baseline, current) : null, [baseline, current])

  async function loadBaseline() {
    if (!jobId || loading) return
    setLoading(true); setError('')
    try { setLoaded(await api<CalculationBaseline>(`/api/planning/calculation-jobs/${jobId}/baseline`, {}, token)) }
    catch (reason) { setError(errorMessage(reason)) }
    finally { setLoading(false) }
  }

  const changes = (difference?.changes ?? []).filter(({ lesson }) =>
    !selectedWeek || mondayOf(lesson.date).toISOString().slice(0, 10) === selectedWeek)
  const pages = Math.max(1, Math.ceil(changes.length / 25))
  const visiblePage = Math.min(pages, page)

  return <section className="week-overview comparison-panel" aria-labelledby={titleId}>
    <h4 id={titleId}>{title}</h4>
    {!difference && <button type="button" disabled={loading} onClick={() => void loadBaseline()}>
      {loading ? 'Загружаем исходный вариант…' : 'Сравнить варианты'}
    </button>}
    {error && <p role="alert">{error}</p>}
    {difference && <>
      <dl className="week-overview-metrics">
        <div><dt>Предложено пар</dt><dd>{baseline?.placed.length} → {current.placed.length}</dd></div>
        <div><dt>Осталось учебных часов</dt><dd>{difference.old.remaining * 2} → {difference.current.remaining * 2}</dd></div>
        <div><dt>Новых назначений</dt><dd>{difference.changes.filter(change => change.kind === 'added').length}</dd></div>
        <div><dt>Прежних назначений исчезло</dt><dd>{difference.changes.filter(change => change.kind === 'removed').length}</dd></div>
        {baseline?.quality && current.quality && <>
          <div><dt>Окна между занятиями</dt><dd>{baseline.quality.groupWindows} → {current.quality.groupWindows}</dd></div>
          <div><dt>Дни с одной предложенной парой</dt><dd>{baseline.quality.singlePairGroupDays} → {current.quality.singlePairGroupDays}</dd></div>
        </>}
      </dl>
      {(difference.old.withoutWeek > 0 || difference.current.withoutWeek > 0) &&
        <p>Остаток без привязки к неделе: {difference.old.withoutWeek * 2} → {difference.current.withoutWeek * 2} уч. ч. Он учтён в общем итоге.</p>}
      {!!difference.rows.length && <div className="comparison-table"><table>
        <caption>Недели с изменениями</caption>
        <thead><tr><th scope="col">Неделя с</th><th scope="col">Предложено пар</th><th scope="col">Остаток, уч. ч.</th></tr></thead>
        <tbody>{difference.rows.map(row => <tr key={row.week}>
          <th scope="row">{row.week}</th><td>{row.before.placed} → {row.after.placed}</td>
          <td>{row.before.remaining * 2} → {row.after.remaining * 2}</td>
        </tr>)}</tbody>
      </table></div>}
      {difference.changes.length === 0
        ? <p>Назначения по времени, участникам, преподавателям и аудиториям совпадают.</p>
        : <details className="comparison-assignments">
          <summary>Изменившиеся назначения</summary>
          <p>Если пара предложена в другое время или с другими ресурсами, в списке появятся прежнее и новое назначения.</p>
          <label>Неделя для сравнения <select value={selectedWeek} onChange={event => { setSelectedWeek(event.target.value); setPage(1) }}>
            <option value="">Все недели</option>
            {difference.rows.map(row => <option key={row.week} value={row.week}>{row.week}</option>)}
          </select></label>
          {!changes.length && <p>В выбранной неделе назначения совпадают.</p>}
          <ul className="week-overview-entries">{changes.slice((visiblePage - 1) * 25, visiblePage * 25).map(({ kind, lesson }, index) =>
            <li key={index}><div><strong>{kind === 'added' ? 'Новое' : 'Прежнее'} · {lesson.date} · {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)}</strong>
            <p>{name('subjects', lesson.subjectId)} · {lesson.kind} · нагрузка №{lesson.workloadId}</p>
            <p>{lesson.participants.map(p => name('groups', p.groupId) + (p.subgroup ? `, подгруппа ${p.subgroup}` : '')).join(' · ')}</p>
            <p>{name('teachers', lesson.teacherId)} · {name('rooms', lesson.roomId)}</p></div></li>)}</ul>
          {pages > 1 && <div className="actions">
            <button type="button" disabled={visiblePage <= 1} onClick={() => setPage(visiblePage - 1)}>Предыдущие изменения</button>
            <span role="status">Страница {visiblePage} из {pages}</span>
            <button type="button" disabled={visiblePage >= pages} onClick={() => setPage(visiblePage + 1)}>Следующие изменения</button>
          </div>}
        </details>}
    </>}
  </section>
}
