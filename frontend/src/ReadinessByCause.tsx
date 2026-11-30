import { useMemo, useState } from 'react'
import { catalogAction, groupByCause, isCalendarIssue } from './readiness'
import type { CatalogTarget, ReadinessCause, ReadinessWorkload } from './readiness'
type Name = (kind: CatalogTarget['kind'], id: number) => string
type Actions = {
  name: Name
  onEditWorkload: (id: number) => void
  onOpenCatalog: (target: CatalogTarget) => void
}
const causePageSize = 25
const affectedPageSize = 15
const dateFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' })

function causeTitle({ issue, target }: ReadinessCause, name: Name) {
  const id = target?.entryIds?.length === 1 ? target.entryIds[0] : undefined
  const resource = target && id != null ? name(target.kind, id) : null
  switch (issue.code) {
    case 'missing_subject': return 'Удалённые дисциплины'
    case 'missing_group': return 'Удалённые группы'
    case 'missing_equipment': return 'Удалённое оборудование'
    case 'no_teachers': return resource ? `Преподаватели не выбраны · ${resource}` : 'Преподаватели не выбраны'
    case 'invalid_teachers': return resource ? `Недоступные преподаватели · ${resource}` : 'Недоступные преподаватели'
    case 'equipment_unavailable': return 'Оснащение аудиторий'
    case 'no_rooms': return 'Подходящие аудитории отсутствуют'
    case 'unverified_capacity':
      if (target?.kind === 'groups') return resource ? `Численность группы · ${resource}` : 'Численность групп'
      return resource ? `Вместимость аудитории · ${resource}` : 'Вместимость аудиторий'
    case 'week_slots': return issue.weekStart ? `Интервалы недели с ${dateFormat.format(new Date(issue.weekStart + 'T00:00:00Z'))}` : 'Интервалы недели'
    case 'calendar_slots': return 'Интервалы за весь период'
    default: return 'Исходные данные'
  }
}

function CauseCard({ cause, name, onEditWorkload, onOpenCatalog }: Actions & { cause: ReadinessCause }) {
  const [expanded, setExpanded] = useState(false)
  const [page, setPage] = useState(1)
  const { issue, target, affected } = cause
  const first = affected[0]
  const commonMessage = affected.every(row => row.message === first.message) ? first.message : null
  const pages = Math.ceil(affected.length / affectedPageSize)
  return <li className="card readiness-cause">
    <h5>{causeTitle(cause, name)}</h5>
    <p>{issue.blocking ? 'Препятствие' : 'Предупреждение'} · Затронуто записей нагрузки — {affected.length}.</p>
    {commonMessage && <p>{commonMessage}</p>}
    <div className="actions">
      {target && <button type="button" onClick={() => onOpenCatalog(target)}>{catalogAction[target.kind]}</button>}
      {affected.length === 1
        ? <button type="button" onClick={() => onEditWorkload(first.id)}>Открыть нагрузку №{first.id}</button>
        : <button type="button" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>Затронутые нагрузки</button>}
    </div>
    {expanded && <>
      <ul className="readiness-affected">{affected.slice((page - 1) * affectedPageSize, page * affectedPageSize).map(row => <li key={row.id}>
        <button type="button" onClick={() => onEditWorkload(row.id)}>№{row.id} · {name('subjects', row.subjectId)}</button>
        {!commonMessage && <p>{row.message}</p>}
      </li>)}</ul>
      {pages > 1 && <div className="actions">
        <button type="button" disabled={page === 1} onClick={() => setPage(page - 1)}>Предыдущие нагрузки</button>
        <span aria-live="polite">Страница {page} из {pages}</span>
        <button type="button" disabled={page === pages} onClick={() => setPage(page + 1)}>Следующие нагрузки</button>
      </div>}
    </>}
  </li>
}

function CauseList({ causes, weekly, ...actions }: Actions & { causes: ReadinessCause[]; weekly?: boolean }) {
  const [page, setPage] = useState(1)
  const pages = Math.ceil(causes.length / causePageSize)
  return <>
    <ul className="catalog-list">{causes.slice((page - 1) * causePageSize, page * causePageSize)
      .map(cause => <CauseCard key={cause.key} cause={cause} {...actions} />)}</ul>
    {pages > 1 && <div className="actions">
      <button type="button" disabled={page === 1} onClick={() => setPage(page - 1)}>{weekly ? 'Предыдущие недели' : 'Предыдущие причины'}</button>
      <span aria-live="polite">Страница {page} из {pages}</span>
      <button type="button" disabled={page === pages} onClick={() => setPage(page + 1)}>{weekly ? 'Следующие недели' : 'Следующие причины'}</button>
    </div>}
  </>
}

export default function ReadinessByCause({ workloads, calendarId, onEditCalendar, ...actions }: Actions & {
  workloads: ReadinessWorkload[]
  calendarId: number
  onEditCalendar: (id: number) => void
}) {
  const [weeksExpanded, setWeeksExpanded] = useState(false)
  const causes = useMemo(() => groupByCause(workloads), [workloads])
  const byResource = causes.filter(cause => !isCalendarIssue(cause.issue.code))
  const wholePeriod = causes.filter(cause => cause.issue.code === 'calendar_slots')
  const byWeek = causes.filter(cause => cause.issue.code === 'week_slots').sort((a, b) => a.key.localeCompare(b.key))
  return <>
    {byResource.length > 0 && <CauseList causes={byResource} {...actions} />}
    {(wholePeriod.length > 0 || byWeek.length > 0) && <section className="card readiness-cause" aria-label="Интервалы календаря">
      <h5>Нехватка интервалов в календаре</h5>
      {byWeek.length > 0 && <p>Затронуто недель — {byWeek.length}.</p>}
      <div className="actions">
        <button type="button" onClick={() => onEditCalendar(calendarId)}>Открыть календарь №{calendarId}</button>
        {byWeek.length > 0 && <button type="button" aria-expanded={weeksExpanded} onClick={() => setWeeksExpanded(!weeksExpanded)}>Проблемные недели</button>}
      </div>
      {wholePeriod.length > 0 && <CauseList causes={wholePeriod} {...actions} />}
      {weeksExpanded && <CauseList causes={byWeek} weekly {...actions} />}
    </section>}
  </>
}
