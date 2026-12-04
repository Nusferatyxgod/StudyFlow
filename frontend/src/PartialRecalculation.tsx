import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { api, ApiError, errorMessage } from './api'
import type { GeneratedDraft, Lesson } from './WorkloadCalculationPanel'
import { UnplacedList } from './WorkloadDiagnostics'
import { workloadLabel } from './workloadPresentation'
import type { CatalogName, UnplacedWorkload, WorkloadIdentity } from './workloadPresentation'
import './PartialRecalculation.css'

type Change = { workloadId: number; number: number; before: Lesson; after: Lesson }
type Preview = {
  id: string | null
  beforeCount: number
  afterCount: number
  changes: Change[]
  failed: UnplacedWorkload[]
  warnings: string[]
  canApply: boolean
}
const maxWorkloads = 50
const maxLessons = 200
const pageSize = 25
const dateFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' })
const formatDate = (date: string) => dateFormat.format(new Date(date + 'T00:00:00Z'))

function timeAndPlace(lesson: Lesson, name: CatalogName) {
  return `${formatDate(lesson.date)} · ${lesson.startsAt.slice(0, 5)}–${lesson.endsAt.slice(0, 5)} · ${name('teachers', lesson.teacherId)} · ${name('rooms', lesson.roomId)}`
}

export default function PartialRecalculation({ draft, token, name, identity, unavailable, onBusyChange, onApplied }: {
  draft: GeneratedDraft
  token: string
  name: CatalogName
  identity: (workloadId: number) => WorkloadIdentity | undefined
  unavailable: boolean
  onBusyChange: (busy: boolean) => void
  onApplied: (updated: GeneratedDraft) => void
}) {
  const id = useId()
  const [selected, setSelected] = useState<number[]>([])
  const [filter, setFilter] = useState('')
  const [page, setPage] = useState(1)
  const [preview, setPreview] = useState<Preview | null>(null)
  const [error, setError] = useState('')
  const [action, setAction] = useState<'preview' | 'apply' | null>(null)
  const [stale, setStale] = useState(false)
  const pending = useRef<AbortController | null>(null)
  const review = useRef<HTMLHeadingElement | null>(null)
  useEffect(() => () => pending.current?.abort(), [])
  const options = useMemo(() => {
    const removed = new Set(draft.removedLessons.map(item => item.workloadId))
    const byId = new Map<number, { lesson: Lesson; count: number; hasRemoved: boolean }>()
    for (const lesson of draft.lessons) {
      const previous = byId.get(lesson.workloadId)
      if (previous) previous.count++
      else byId.set(lesson.workloadId, { lesson, count: 1, hasRemoved: removed.has(lesson.workloadId) })
    }
    return [...byId.values()]
  }, [draft.lessons, draft.removedLessons])
  const selectedIds = new Set(selected)
  const chosenCount = options.filter(row => selectedIds.has(row.lesson.workloadId)).reduce((sum, row) => sum + row.count, 0)
  const shown = options.map(row => ({
    ...row,
    label: workloadLabel(row.lesson.workloadId, identity(row.lesson.workloadId) ?? row.lesson, name),
  })).filter(row => `${row.label} ${row.lesson.workloadId}`.toLocaleLowerCase('ru-RU').includes(filter.trim().toLocaleLowerCase('ru-RU')))
  const pages = Math.max(1, Math.ceil(shown.length / pageSize))
  const visiblePage = Math.min(page, pages)
  const locked = unavailable || action !== null || stale
  const valid = selected.length > 0 && selected.length <= maxWorkloads && chosenCount <= maxLessons
  const path = `/api/planning/generated-drafts/${draft.id}/partial-recalculation`

  function toggle(workloadId: number, checked: boolean) {
    setSelected(rows => checked ? [...rows, workloadId] : rows.filter(key => key !== workloadId))
    setPreview(null)
    setError('')
  }

  async function run(kind: 'preview' | 'apply') {
    if (locked || !valid || pending.current) return
    if (kind === 'apply' && (!preview?.id || !preview.canApply || !preview.changes.length || preview.failed.length || preview.beforeCount !== preview.afterCount || preview.beforeCount !== chosenCount)) return
    const controller = new AbortController()
    pending.current = controller
    setAction(kind)
    setError('')
    onBusyChange(true)
    try {
      if (kind === 'preview') {
        setPreview(null)
        const result = await api<Preview>(path + '/preview', {
          method: 'POST', body: JSON.stringify({ expectedVersion: draft.version, workloadIds: selected }), signal: controller.signal,
        }, token)
        if (controller.signal.aborted) return
        setPreview(result)
        requestAnimationFrame(() => review.current?.focus())
      } else {
        const saved = await api<GeneratedDraft>(path + `/${preview!.id}/apply`, {
          method: 'POST', body: JSON.stringify({ expectedVersion: draft.version }), signal: controller.signal,
        }, token)
        if (!controller.signal.aborted) onApplied(saved)
      }
    } catch (failure) {
      if (controller.signal.aborted) return
      setError(errorMessage(failure))
      if (failure instanceof ApiError && failure.status === 409) {
        setPreview(null)
        if (kind === 'apply') setStale(true)
      }
    } finally {
      if (pending.current === controller) pending.current = null
      onBusyChange(false)
      if (!controller.signal.aborted) setAction(null)
    }
  }

  return <details className="partial-recalc">
    <summary>Пересчитать часть черновика</summary>
    <p>Выберите, какие нагрузки можно передвинуть. Не выбранные пары и пары других черновиков остаются на своих местах. Расписание студентов не изменится.</p>
    <label htmlFor={id}>Найти нагрузку для пересчёта</label>
    <input type="search" id={id} value={filter} onChange={e => { setFilter(e.target.value); setPage(1) }} />
    <fieldset disabled={locked}>
      <legend>Нагрузки, которые можно передвинуть</legend>
      {!shown.length && <p>Нагрузки не найдены.</p>}
      {shown.slice((visiblePage - 1) * pageSize, visiblePage * pageSize).map(row => {
        const key = row.lesson.workloadId
        const checked = selectedIds.has(key)
        return <label className="check" key={key}><input type="checkbox" checked={checked}
          disabled={row.hasRemoved || !checked && (selected.length >= maxWorkloads || chosenCount + row.count > maxLessons)}
          onChange={e => toggle(key, e.target.checked)} />
          <span>{row.label} · пар: {row.count}{row.hasRemoved && ' · есть удалённые пары'}</span>
        </label>
      })}
    </fieldset>
    {pages > 1 && <div className="actions"><span>Страница {visiblePage} из {pages}</span>
      <button type="button" onClick={() => setPage(visiblePage - 1)} disabled={visiblePage <= 1}>Предыдущие нагрузки</button>
      <button type="button" onClick={() => setPage(visiblePage + 1)} disabled={visiblePage >= pages}>Следующие нагрузки</button>
    </div>}
    <p role="status">Выбрано нагрузок: {selected.length} из {maxWorkloads}, пар: {chosenCount} из {maxLessons}. Остальные пары черновика: {draft.lessons.length - chosenCount}.</p>
    <div className="actions">
      <button type="button" disabled={locked || !valid} onClick={() => void run('preview')}>{action === 'preview' ? 'Пересчитываем…' : 'Посмотреть изменения'}</button>
      {selected.length > 0 && <button type="button" disabled={locked} onClick={() => { setSelected([]); setPreview(null); setError('') }}>Очистить выбор для пересчёта</button>}
    </div>
    {error && <p role="alert">{error}{stale && ' Обновите данные расчёта и проверьте изменения заново.'}</p>}
    {preview && <div className="partial-recalc__review">
      <h4 tabIndex={-1} ref={review}>Что изменится в черновике</h4>
      <p>Выбранные занятия: было {preview.beforeCount}, удалось разместить {preview.afterCount}. Предложено изменить: {preview.changes.length}.</p>
      {preview.warnings.length > 0 && <ul>{[...new Set(preview.warnings)].map(warning => <li key={warning}>{warning}</li>)}</ul>}
      {preview.failed.length > 0 && <UnplacedList rows={preview.failed} identity={identity} name={name} />}
      {!!preview.changes.length && <ul className="partial-recalc__changes">{preview.changes.map(change =>
        <li key={`${change.workloadId}:${change.number}`}>
          <strong>{workloadLabel(change.workloadId, identity(change.workloadId) ?? change.before, name)}</strong>
          <p><b>Было:</b> {timeAndPlace(change.before, name)}</p>
          <p><b>Предложено:</b> {timeAndPlace(change.after, name)}</p>
        </li>)}</ul>}
      {preview.id && preview.canApply && !!preview.changes.length && !preview.failed.length && preview.beforeCount === preview.afterCount && preview.beforeCount === chosenCount
        ? <div className="actions"><button type="button" disabled={locked} onClick={() => void run('apply')}>{action === 'apply' ? 'Сохраняем…' : 'Применить изменения к черновику'}</button>
          <button type="button" disabled={locked} onClick={() => setPreview(null)}>Отменить просмотр пересчёта</button></div>
        : <p role="note">Изменения не применены. Черновик остался прежним.</p>}
    </div>}
  </details>
}
