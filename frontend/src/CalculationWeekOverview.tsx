import { useMemo, useState } from 'react'
import type { Data } from './CatalogPanel'
import UnavailabilityEditor from './UnavailabilityEditor'
import type { UnavailabilityReference } from './unavailability'

type Candidate = { date: string; startsAt: string; endsAt: string; teacherId: number; roomId: number; capacityUnchecked: boolean }
type Diagnosis = { checked: number; limitReached: boolean; setupIssue: string | null;
  rejections: { kind: string; count: number; example: Candidate; detail: string; restriction?: UnavailabilityReference | null }[];
  suggestions: { candidate: Candidate; warnings: string[] }[] }
type Week = { weekStart: string; label: string | null; planned: number; assigned: number; placed: number; reason: string | null; diagnosis?: Diagnosis }
type RestrictionEditor = { data: Data; token: string; onChanged: () => void }
type CatalogName = (kind: 'subjects' | 'groups' | 'teachers' | 'rooms', id: number) => string
const rejectionLabels: Record<string, string> = {
  groupUnavailable: 'Недоступна группа или подгруппа', teacherUnavailable: 'Недоступен преподаватель',
  roomUnavailable: 'Недоступна аудитория', occupied: 'Пересечение с другой парой',
}
export type WorkloadWeekCoverage = {
  workloadId: number
  subjectId: number
  kind: string
  participants: { groupId: number; subgroup: number }[]
  weeks: Week[]
}
export type WeekSelection = { weekStart: string; workloadIds: number[] }

function remaining(week: Pick<Week, 'planned' | 'assigned' | 'placed'>) {
  return Math.max(0, week.planned - week.assigned - week.placed)
}

export default function CalculationWeekOverview({ coverage, name, onShow, restrictionEditor }: {
  coverage: WorkloadWeekCoverage[]
  name: CatalogName
  onShow: (selection: WeekSelection) => void
  restrictionEditor?: RestrictionEditor
}) {
  const [selectedWeek, setSelectedWeek] = useState('')
  const [page, setPage] = useState(1)
  const weeks = useMemo(() => {
    const byWeek = new Map<string, { totals: Week; entries: { workload: WorkloadWeekCoverage; week: Week }[] }>()
    for (const workload of coverage) {
      for (const week of workload.weeks) {
        let entry = byWeek.get(week.weekStart)
        if (!entry) {
          entry = { totals: { ...week, planned: 0, assigned: 0, placed: 0, reason: null, diagnosis: undefined }, entries: [] }
          byWeek.set(week.weekStart, entry)
        }
        entry.totals.planned += week.planned
        entry.totals.assigned += week.assigned
        entry.totals.placed += week.placed
        entry.entries.push({ workload, week })
      }
    }
    return [...byWeek.values()].sort((left, right) => left.totals.weekStart.localeCompare(right.totals.weekStart))
  }, [coverage])
  const selected = weeks.find(week => week.totals.weekStart === selectedWeek) ?? weeks[0]
  if (!selected) return null
  const { totals, entries } = selected
  const weekFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' })
  const shortWeekFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', timeZone: 'UTC' })
  const multipleYears = weeks[0].totals.weekStart.slice(0, 4) !== weeks[weeks.length - 1].totals.weekStart.slice(0, 4)
  const displayDate = (date: string) => weekFormat.format(new Date(date + 'T00:00:00Z'))
  const pageCount = Math.ceil(entries.length / 25)
  const visiblePage = Math.min(page, pageCount)

  return <section className="week-overview" aria-labelledby="week-overview-title">
    <h4 id="week-overview-title">Нагрузка по неделям</h4>
    <p>Сводка по записям с недельным планом. Все значения в учебных часах. Общая пара учитывается один раз.</p>
    <div className="week-overview-list" role="group" aria-label="Учебные недели">
      {weeks.map(({ totals: week }) => {
        const missing = remaining(week)
        const status = missing ? `Осталось ${missing * 2} ч. из ${week.planned * 2}` : `${week.planned * 2} ч. размещено`
        return <button type="button" key={week.weekStart} aria-label={`${displayDate(week.weekStart)} · ${status}`}
          aria-pressed={week.weekStart === totals.weekStart} onClick={() => { setSelectedWeek(week.weekStart); setPage(1) }}>
        <strong>{shortWeekFormat.format(new Date(week.weekStart + 'T00:00:00Z'))}{multipleYears && ` ${week.weekStart.slice(0, 4)}`}</strong>
        <span className="week-overview-bar" aria-hidden="true">
          <span className="week-hours-assigned" style={{ flexGrow: week.assigned }} />
          <span className="week-hours-placed" style={{ flexGrow: week.placed }} />
          <span className="week-hours-missing" style={{ flexGrow: remaining(week) }} />
        </span>
        <span className={missing ? 'week-overview-deficit' : ''}>{status}</span>
      </button>
      })}
    </div>
    <div className="week-overview-detail">
      <div className="week-overview-heading">
        <h5>Неделя с {displayDate(totals.weekStart)}{totals.label && ` · ${totals.label}`}</h5>
        {totals.placed > 0 && <button type="button"
          onClick={() => onShow({ weekStart: totals.weekStart, workloadIds: entries.map(entry => entry.workload.workloadId) })}>Показать пары недели</button>}
      </div>
      <dl className="week-overview-metrics">
        <div><dt>По плану</dt><dd>{totals.planned * 2} ч.</dd></div>
        <div><dt>Уже в черновиках</dt><dd>{totals.assigned * 2} ч.</dd></div>
        <div><dt>В этом расчёте</dt><dd>{totals.placed * 2} ч.</dd></div>
        <div><dt>Осталось</dt><dd>{remaining(totals) * 2} ч.</dd></div>
      </dl>
      <ul className="week-overview-entries">
        {entries.slice((visiblePage - 1) * 25, visiblePage * 25).map(({ workload, week }) => <li key={`${totals.weekStart}-${workload.workloadId}`}>
          <div><strong>{name('subjects', workload.subjectId)} · {workload.kind}</strong>
            <p>Нагрузка №{workload.workloadId} · {workload.participants.map(p => name('groups', p.groupId) + (p.subgroup ? `, подгруппа ${p.subgroup}` : '')).join(' · ')}</p>
            <p>План {week.planned * 2} ч. · в черновиках {week.assigned * 2} ч. · в расчёте {week.placed * 2} ч. · осталось {remaining(week) * 2} ч.</p>
            {week.reason && week.reason !== week.diagnosis?.setupIssue && <p className="week-overview-deficit">{week.reason}</p>}
            {week.diagnosis && <WeekDiagnosis diagnosis={week.diagnosis} name={name} workloadId={workload.workloadId} editor={restrictionEditor} />}
          </div>
          {week.placed > 0 && <button type="button" aria-label={`Показать пары нагрузки №${workload.workloadId}`}
            onClick={() => onShow({ weekStart: totals.weekStart, workloadIds: [workload.workloadId] })}>Пары нагрузки</button>}
        </li>)}
      </ul>
      {pageCount > 1 && <div className="actions">
        <button type="button" disabled={visiblePage <= 1} onClick={() => setPage(visiblePage - 1)}>Предыдущие записи недели</button>
        <span role="status">Страница {visiblePage} из {pageCount}</span>
        <button type="button" disabled={visiblePage >= pageCount} onClick={() => setPage(visiblePage + 1)}>Следующие записи недели</button>
      </div>}
    </div>
  </section>
}

function WeekDiagnosis({ diagnosis, name, workloadId, editor }: {
  diagnosis: Diagnosis; name: CatalogName; workloadId: number; editor?: RestrictionEditor
}) {
  const [restriction, setRestriction] = useState<UnavailabilityReference | null>(null)
  const [updated, setUpdated] = useState(false)
  function describe(item: Candidate) {
    return `${item.date} · ${item.startsAt.slice(0, 5)}–${item.endsAt.slice(0, 5)} · ${name('teachers', item.teacherId)} · ${name('rooms', item.roomId)}`
  }

  return <details className="week-diagnosis">
    <summary>Диагностика нагрузки №{workloadId}</summary>
    {diagnosis.setupIssue
      ? <p>{diagnosis.setupIssue}</p>
      : <p>Проверено сочетаний интервала, преподавателя и аудитории: {diagnosis.checked}.{diagnosis.limitReached && ' Достигнут предел проверки, часть вариантов осталась непроверенной.'}</p>}
    {!!diagnosis.rejections.length && <dl>
      {diagnosis.rejections.map(rejection => <div key={rejection.kind}>
        <dt>{rejectionLabels[rejection.kind] ?? rejection.kind} · {rejection.count}</dt>
        <dd>{describe(rejection.example)}<br />{rejection.detail}
          {editor && rejection.restriction && <div className="actions">
            <button type="button" onClick={() => { setUpdated(false); setRestriction(rejection.restriction ?? null) }}>Открыть ограничение №{rejection.restriction.id}</button>
          </div>}
        </dd>
      </div>)}
    </dl>}
    {editor && restriction && <UnavailabilityEditor key={restriction.id} reference={restriction} data={editor.data} token={editor.token}
      onClose={() => setRestriction(null)} onSaved={() => { setRestriction(null); setUpdated(true); editor.onChanged() }} />}
    {updated && <p role="status">Ограничение изменено. Запустите новый расчёт с актуальными данными. <a href="#calculation-rerun">Перейти к повторному расчёту</a></p>}
    {!!diagnosis.suggestions.length && <>
      <strong>Свободные варианты для одной пары</strong>
      <p>Каждый вариант проверен отдельно по снимку результата. Перед ручным сохранением проверьте актуальную занятость.</p>
      <ul>{diagnosis.suggestions.map(({ candidate, warnings }) => <li key={`${candidate.date}-${candidate.startsAt}`}>
        {describe(candidate)}
        {candidate.capacityUnchecked && <p>Вместимость не подтверждена.</p>}
        {!!warnings.length && <p>{warnings.join(' ')}</p>}
      </li>)}</ul>
    </>}
  </details>
}
