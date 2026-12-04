import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'

import UnavailabilityFields from './UnavailabilityFields'
import { emptyUnavailability, unavailableWeekdays } from './unavailability'
import type { UnavailabilityItem } from './unavailability'
export default function UnavailabilityPanel({ session, data, loadingCatalog, availabilityRevision }: { session: Session; data: Data; loadingCatalog: boolean; availabilityRevision: number }) {
  const [items, setItems] = useState<UnavailabilityItem[]>([])
  const [input, setInput] = useState(emptyUnavailability)
  const [formRevision, setFormRevision] = useState(0)
  const [deleting, setDeleting] = useState<UnavailabilityItem | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [refresh, setRefresh] = useState(0)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    api<UnavailabilityItem[]>('/api/planning/unavailability', { signal: controller.signal }, session.token)
      .then(rows => { setItems(rows); setLoading(false) })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh, availabilityRevision])
  function reload() { setLoading(true); setRefresh(x => x + 1) }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setError(''); setMessage(''); setBusy(true)
    try { await api('/api/planning/unavailability', { method: 'POST', body: JSON.stringify({ version: 0, input }) }, session.token); setInput(emptyUnavailability()); setFormRevision(value => value + 1); setMessage('Ограничение сохранено. Проверьте ранее созданные занятия.'); reload() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function remove() {
    if (!deleting) return
    setError(''); setMessage(''); setBusy(true)
    try { await api(`/api/planning/unavailability/${deleting.id}?version=${deleting.version}`, { method: 'DELETE' }, session.token); setDeleting(null); setMessage('Ограничение удалено.'); reload() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  return <details className="card planning-option"><summary><span className="option-icon" aria-hidden="true">03</span><span className="option-copy"><strong>Недоступность ресурсов</strong><small>Отметьте, когда группы, преподаватели и аудитории заняты.</small></span></summary>
    <p>Укажите конкретную дату или повторение по дням недели для преподавателей, аудиторий и групп. Подбор, сохранение ручной пары и публикация общего черновика учитывают эти ограничения. Ранее созданные занятия не изменяются; проверьте их перед публикацией. Импортированные черновики пока используют свои ограничения.</p>
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем ограничения…' : message}</p>
    <button disabled={busy || loading} onClick={reload}>Обновить ограничения</button>
    {!loading && <><p>Ограничений: {items.length}</p><ul className="catalog-list">{items.map(item => <li className="card" key={item.id}>
      <p>{item.input.kind === 'teachers' ? 'Преподаватель' : item.input.kind === 'rooms' ? 'Аудитория' : 'Группа'}: {data[item.input.kind].find(x => x.id === item.input.resourceId)?.name ?? `Удалённая запись №${item.input.resourceId}`}{item.input.kind === 'groups' && (item.input.subgroup ? ` · подгруппа ${item.input.subgroup}` : ' · вся группа')}</p>
      <p>{item.input.until ? `${item.input.date} – ${item.input.until} · ${(item.input.weekdays ?? []).map(day => unavailableWeekdays[day - 1]).join(', ')}` : item.input.date} · {item.input.startsAt.slice(0, 5)}–{item.input.endsAt.slice(0, 5)} · {item.input.reason}</p>
      {!!item.input.excludedDates?.length && <p>Исключённые даты: {item.input.excludedDates.join(', ')}</p>}
      {canEdit && <button disabled={busy} onClick={() => setDeleting(item)}>Удалить ограничение №{item.id}</button>}
    </li>)}</ul></>}
    {deleting && <div className="card"><p>Удалить ограничение №{deleting.id}?</p><button disabled={busy} onClick={() => void remove()}>Подтвердить удаление ограничения</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
    {canEdit && <div className="card"><h3>Новое ограничение</h3>
      <UnavailabilityFields key={formRevision} input={input} setInput={setInput} data={data} disabled={busy || loading || loadingCatalog} onSubmit={save} />
    </div>}
  </details>
}
