import { useEffect, useRef, useState } from 'react'
import type { Ref } from 'react'
import { api, errorMessage } from './api'

export type CatalogTarget = { kind: 'groups' | 'rooms' | 'subjects'; entryIds?: number[] | null }
type Issue = { code: string; message: string; blocking: boolean; weekStart?: string | null; catalogTarget?: CatalogTarget | null }
const catalogAction = { groups: 'Уточнить численность групп', rooms: 'Открыть аудитории', subjects: 'Открыть закрепления преподавателей' }
type Readiness = {
  checkedWorkloads: number
  pairsToSchedule: number
  blockedWorkloads: number
  workloadsWithIssues: { workloadId: number; subjectId: number; remaining: number; issues: Issue[] }[]
}

export default function CalculationReadinessPanel({ token, calendarId, workloadIds, allowUnverifiedCapacity, subjectName, headingRef, onEditWorkload, onEditCalendar, onOpenCatalog }: {
  token: string
  calendarId: number
  workloadIds: number[]
  allowUnverifiedCapacity: boolean
  subjectName: (id: number) => string
  headingRef: Ref<HTMLHeadingElement>
  onEditWorkload: (id: number) => void
  onEditCalendar: (id: number) => void
  onOpenCatalog: (target: CatalogTarget) => void
}) {
  const [report, setReport] = useState<Readiness | null>(null)
  const [page, setPage] = useState(1)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const pending = useRef<AbortController | null>(null)
  useEffect(() => () => pending.current?.abort(), [])

  async function check() {
    if (pending.current) return
    const controller = new AbortController()
    pending.current = controller
    setBusy(true); setReport(null); setError(''); setPage(1)
    try {
      const result = await api<Readiness>('/api/planning/workload-calculation/readiness', {
        method: 'POST', signal: controller.signal,
        body: JSON.stringify({ calendarId, workloadIds, allowUnverifiedCapacity }),
      }, token)
      if (!controller.signal.aborted) setReport(result)
    } catch (reason) {
      if (!controller.signal.aborted) setError(errorMessage(reason))
    } finally {
      if (pending.current === controller) pending.current = null
      if (!controller.signal.aborted) setBusy(false)
    }
  }

  const pages = Math.ceil((report?.workloadsWithIssues.length ?? 0) / 25)
  return <section className="card" aria-label="Готовность к расчёту">
    <h4 ref={headingRef} tabIndex={-1}>Готовность к расчёту</h4>
    <button type="button" disabled={busy || !calendarId || !workloadIds.length} onClick={() => void check()}>
      Проверить исходные данные
    </button>
    {busy && <p role="status">Проверяем календарь, нагрузку и справочники…</p>}
    {error && <p role="alert">{error}</p>}
    {report && <>
      <p role="status">Проверено записей — {report.checkedWorkloads}. Осталось пар — {report.pairsToSchedule}.
        {report.blockedWorkloads > 0 && ` Записи с препятствиями — ${report.blockedWorkloads}.`}
        {!report.workloadsWithIssues.length && ' Проблем в исходных данных не выявлено.'}
      </p>
      <p>Проверка использует текущий снимок данных. Занятость и ограничения доступности учитываются при расчёте.</p>
      {!!report.workloadsWithIssues.length && <ul className="catalog-list">
        {report.workloadsWithIssues.slice((page - 1) * 25, page * 25).map(row => <li key={row.workloadId} className="card">
          <strong>№{row.workloadId} · {subjectName(row.subjectId)}</strong>
          <div className="actions">
            <button type="button" onClick={() => onEditWorkload(row.workloadId)}>Открыть нагрузку №{row.workloadId}</button>
            {row.issues.some(issue => issue.code === 'calendar_slots' || issue.code === 'week_slots') &&
              <button type="button" onClick={() => onEditCalendar(calendarId)}>Открыть календарь №{calendarId}</button>}
            {row.issues.map(({ code, catalogTarget }) => catalogTarget &&
              <button type="button" key={code} onClick={() => onOpenCatalog(catalogTarget)}>{catalogAction[catalogTarget.kind]}</button>)}
          </div>
          <ul>{row.issues.map(issue => <li key={issue.code + (issue.weekStart ?? '')}>
            <strong>{issue.blocking ? 'Препятствие' : 'Предупреждение'}</strong>
            {issue.weekStart && ` · неделя с ${issue.weekStart}`} · {issue.message}
          </li>)}</ul>
        </li>)}
      </ul>}
      {pages > 1 && <div className="actions">
        <button type="button" disabled={page === 1} onClick={() => setPage(page - 1)}>Предыдущие замечания</button>
        <span role="status">Страница {page} из {pages}</span>
        <button type="button" disabled={page === pages} onClick={() => setPage(page + 1)}>Следующие замечания</button>
      </div>}
    </>}
  </section>
}
