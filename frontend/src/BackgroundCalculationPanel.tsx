import { useEffect, useState } from 'react'
import { api, errorMessage } from './api'
import SavedCalculationComparison from './SavedCalculationComparison'
import type { Data } from './CatalogPanel'
import type { CalculationRequest, Result } from './WorkloadCalculationPanel'

type Job = { id: string; status: string; phase: string; placed: number; total: number; solverSeconds: number; hasBaseline?: boolean; attempts: number; elapsedMs: number; createdAt: string; error: string | null }
const states: Record<string, string> = { queued: 'В очереди', running: 'Выполняется', pausing: 'Останавливается', paused: 'Остановлен', completed: 'Завершён', failed: 'Ошибка' }

export default function BackgroundCalculationPanel({ token, canEdit, disabled, resultDisabled, remaining, name, request, recentJobId, onResult }: {
  token: string; canEdit: boolean; disabled: boolean; resultDisabled: boolean; remaining: number; name: (kind: keyof Data, id: number) => string; request: CalculationRequest; recentJobId: string | null; onResult: (result: Result, jobId: string, hasBaseline: boolean) => void
}) {
  const [jobs, setJobs] = useState<Job[]>([])
  const [seconds, setSeconds] = useState(60)
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [checkpoint, setCheckpoint] = useState<{ id: string; lessons: Result['placed']; warnings: string[] } | null>(null)
  const [checkpointPage, setCheckpointPage] = useState(1)
  const partitioned = request.workloadIds.length > 50 || remaining > 200
  const completedJobs = jobs.filter(job => job.status === 'completed')
  const checkpointPages = Math.max(1, Math.ceil((checkpoint?.lessons.length ?? 0) / 50))
  const visibleCheckpointPage = Math.min(checkpointPage, checkpointPages)
  const checkpointLessons = [...(checkpoint?.lessons ?? [])]
    .sort((left, right) => left.date.localeCompare(right.date) || left.startsAt.localeCompare(right.startsAt) || left.workloadId - right.workloadId || left.number - right.number)
    .slice((visibleCheckpointPage - 1) * 50, visibleCheckpointPage * 50)
  useEffect(() => {
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    async function poll() {
      try {
        const rows = await api<Job[]>('/api/planning/calculation-jobs', { signal: controller.signal }, token)
        if (!controller.signal.aborted) { setJobs(rows); setLoading(false) }
      } catch (e) { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } }
      if (!controller.signal.aborted) timer = setTimeout(() => void poll(), 2000)
    }
    void poll()
    return () => { controller.abort(); clearTimeout(timer) }
  }, [token, refresh])

  async function action(run: () => Promise<void>) {
    setBusy(true); setError('')
    try { await run(); setRefresh(x => x + 1) }
    catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  return <section id="background-calculation" className="calculation-progress" aria-label="Фоновые расчёты">
    <h3>Фоновые расчёты</h3>
    <p>Можно закрыть страницу. Задача и найденные варианты сохраняются на сервере. После перезапуска поиск возобновляется с последнего сохранённого варианта.</p>
    <p>Используются выбранные выше календарь, нагрузка и пожелания. Поддерживаются до 1000 записей нагрузки и 10 000 новых занятий за задачу.</p>
    <p>{partitioned ? 'Выбран большой набор: сервер разделит нагрузку на части и согласует общих преподавателей, аудитории и группы.' : 'До 50 записей и 200 новых занятий используется обычный расчёт; больший набор автоматически рассчитывается по частям.'}</p>
    <label htmlFor="background-solver-seconds">{partitioned ? 'Общий бюджет попытки, секунд' : 'Предел работы решателя, секунд'}</label>
    <input id="background-solver-seconds" type="number" min={5} max={1800} step={1} value={seconds} disabled={busy || !canEdit} onChange={e => setSeconds(Number(e.target.value))} />
    {partitioned
      ? <p>Бюджет делится между расчётом частей и их согласованием, включая подготовку моделей. Фиксация исходного снимка и сохранение результата занимают дополнительное время. Продолжение сохраняет снимок данных и даёт новой попытке такой же общий бюджет.</p>
      : <p>Подготовка и сохранение занимают дополнительное время. Повторный запуск даёт решателю такой же предел времени.</p>}
    <button type="button" disabled={busy || disabled || !canEdit || !Number.isInteger(seconds) || seconds < 5 || seconds > 1800}
      onClick={() => void action(async () => { await api('/api/planning/calculation-jobs', { method: 'POST', body: JSON.stringify({ calculation: request, solverSeconds: seconds }) }, token) })}>Запустить в фоне</button>
    {error && <p role="alert">{error}</p>}
    {loading && <p role="status">Загружаем задачи…</p>}
    {!loading && !jobs.length && <p>Фоновых задач пока нет.</p>}
    <p>Последние 30 задач. Перед сохранением в черновик результат повторно проверяется по актуальным данным.</p>
    {completedJobs.length >= 2 && <SavedCalculationComparison jobs={completedJobs} token={token} name={name} />}
    <ul>{jobs.map(job => <li key={job.id} data-job-id={job.id}>
      <p>{job.id === recentJobId && <strong>Повторный запуск · </strong>}<strong>{states[job.status] ?? job.status}</strong> · {new Date(job.createdAt).toLocaleString('ru-RU')} · размещено {job.placed} из {job.total} · попытка {job.attempts} · {Math.round(job.elapsedMs / 1000)} с</p>
      {job.error && <p>{job.error}</p>}
      {canEdit && ['queued', 'running'].includes(job.status) && <button type="button" disabled={busy} onClick={() => void action(async () => { await api(`/api/planning/calculation-jobs/${job.id}/pause`, { method: 'POST' }, token) })}>Остановить с сохранением</button>}
      {canEdit && (['paused', 'failed'].includes(job.status) || job.status === 'completed' && job.placed < job.total) && <button type="button" disabled={busy} onClick={() => void action(async () => { await api(`/api/planning/calculation-jobs/${job.id}/resume`, { method: 'POST' }, token) })}>Продолжить</button>}
      {job.placed > 0 && <button type="button" disabled={busy} onClick={() => void action(async () => {
        const value = await api<{ lessons: Result['placed']; warnings: string[] }>(`/api/planning/calculation-jobs/${job.id}/checkpoint`, {}, token)
        setCheckpoint({ id: job.id, ...value }); setCheckpointPage(1)
      })}>Посмотреть сохранённый вариант</button>}
      {job.status === 'completed' && <button type="button" disabled={busy || resultDisabled} onClick={() => void action(async () => {
        const result = await api<Result>(`/api/planning/calculation-jobs/${job.id}/result`, {}, token)
        onResult(result, job.id, job.hasBaseline === true)
      })}>Открыть итог ниже</button>}
    </li>)}</ul>
    {checkpoint && <details open><summary>Сохранённый вариант · занятий: {checkpoint.lessons.length}</summary>
      <p>Это контрольная точка. Для сохранения в черновик откройте итог завершённой задачи.</p>
      {checkpoint.warnings.map((warning, i) => <p key={i}>{warning}</p>)}
      <p role="status">Страница сохранённого варианта: {visibleCheckpointPage} из {checkpointPages}; на странице занятий: {checkpointLessons.length}.</p>
      {checkpointPages > 1 && <div className="actions"><button type="button" disabled={visibleCheckpointPage <= 1} onClick={() => setCheckpointPage(visibleCheckpointPage - 1)}>Предыдущие занятия сохранённого варианта</button><button type="button" disabled={visibleCheckpointPage >= checkpointPages} onClick={() => setCheckpointPage(visibleCheckpointPage + 1)}>Следующие занятия сохранённого варианта</button></div>}
      <ul>{checkpointLessons.map(lesson => <li key={`${lesson.workloadId}-${lesson.number}`}>Нагрузка №{lesson.workloadId} · {lesson.date} · {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {name('subjects', lesson.subjectId)} · {name('teachers', lesson.teacherId)} · {name('rooms', lesson.roomId)}{lesson.capacityUnchecked ? ' · вместимость не проверена' : ''}</li>)}</ul>
    </details>}
  </section>
}
