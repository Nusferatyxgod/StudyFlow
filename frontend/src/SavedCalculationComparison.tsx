import { useState } from 'react'
import { api, errorMessage } from './api'
import CalculationComparison from './CalculationComparison'
import type { Data } from './CatalogPanel'
import type { Result } from './WorkloadCalculationPanel'

type SavedJob = { id: string; createdAt: string; placed: number; total: number }

function jobLabel(job: SavedJob) {
  return `${new Date(job.createdAt).toLocaleString('ru-RU')} · ${job.placed} из ${job.total} пар · ${job.id.slice(0, 8)}`
}

function preferences(result: Result) {
  const enabled = [
    result.spreadAcrossDays && 'Распределять пары одной нагрузки по дням',
    result.spreadGroupDays && 'Распределять занятия группы по дням',
    result.minimizeGroupGaps && 'Сокращать окна',
    result.preferEarlier && 'Предпочитать раннее начало',
    result.allowUnverifiedCapacity && 'Допускать непроверенную вместимость',
  ].filter(Boolean)
  return enabled.length ? enabled.join(' · ') : 'Пожелания к расстановке не заданы'
}

function scopeNote(before: Result, after: Result) {
  const original = new Map(before.workloadVersions.map(workload => [workload.id, workload.version]))
  if (before.calendarId !== after.calendarId || original.size !== after.workloadVersions.length ||
      after.workloadVersions.some(workload => !original.has(workload.id))) {
    return 'Календарь или набор нагрузок различаются. Показатели относятся к разным объёмам и условиям.'
  }
  if (before.calendarVersion !== after.calendarVersion ||
      after.workloadVersions.some(workload => original.get(workload.id) !== workload.version)) {
    return 'Календарь или нагрузки были изменены между расчётами.'
  }
  return 'Оба варианта рассчитаны для одного календаря и набора нагрузок. Каждый учитывает свой снимок занятости.'
}

export default function SavedCalculationComparison({ jobs, token, name }: {
  jobs: SavedJob[]; token: string; name: (kind: keyof Data, id: number) => string
}) {
  const [firstId, setFirstId] = useState('')
  const [secondId, setSecondId] = useState('')
  const [comparison, setComparison] = useState<{ before: Result; after: Result } | null>(null)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const first = jobs.find(job => job.id === firstId)
  const second = jobs.find(job => job.id === secondId)

  async function compare() {
    if (!first || !second || first.id === second.id || loading) return
    setLoading(true); setError(''); setComparison(null)
    try {
      const [before, after] = await Promise.all([first, second].map(job =>
        api<Result>(`/api/planning/calculation-jobs/${job.id}/result`, {}, token)))
      setComparison({ before, after })
    } catch (reason) { setError(errorMessage(reason)) }
    finally { setLoading(false) }
  }

  return <section className="card" aria-label="Сравнение сохранённых расчётов">
    <h4>Сравнить сохранённые расчёты</h4>
    <div className="saved-comparison-fields">
      <label>Первый расчёт <select value={first?.id ?? ''} disabled={loading} onChange={event => {
        setFirstId(event.target.value); setComparison(null); setError('')
      }}>
        <option value="">Выберите расчёт</option>
        {jobs.map(job => <option key={job.id} value={job.id} disabled={job.id === secondId}>{jobLabel(job)}</option>)}
      </select></label>
      <label>Второй расчёт <select value={second?.id ?? ''} disabled={loading} onChange={event => {
        setSecondId(event.target.value); setComparison(null); setError('')
      }}>
        <option value="">Выберите расчёт</option>
        {jobs.map(job => <option key={job.id} value={job.id} disabled={job.id === firstId}>{jobLabel(job)}</option>)}
      </select></label>
    </div>
    <button type="button" disabled={loading || !first || !second} onClick={() => void compare()}>Сравнить выбранные итоги</button>
    {loading && <p role="status">Загружаем оба результата…</p>}
    {error && <p role="alert">{error}</p>}
    {comparison && <>
      <dl className="week-overview-metrics">
        <div><dt>Пожелания первого расчёта</dt><dd>{preferences(comparison.before)}</dd></div>
        <div><dt>Пожелания второго расчёта</dt><dd>{preferences(comparison.after)}</dd></div>
      </dl>
      <p>{scopeNote(comparison.before, comparison.after)}</p>
      <CalculationComparison key={`${comparison.before.calculationId}-${comparison.after.calculationId}`}
        original={comparison.before} current={comparison.after} token={token} name={name} title="Различия между вариантами" />
    </>}
  </section>
}
