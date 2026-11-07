import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'

type Input = { kind: 'teachers' | 'rooms' | 'groups'; resourceId: number; subgroup: number; date: string; startsAt: string; endsAt: string; reason: string; until: string | null; weekdays: number[] | null; excludedDates: string[] | null }
type Item = { id: number; version: number; input: Input }
const blank = (): Input => ({ kind: 'teachers', resourceId: 0, subgroup: 0, date: '', startsAt: '', endsAt: '', reason: '', until: null, weekdays: null, excludedDates: null })
const weekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье']
export default function UnavailabilityPanel({ session, data, loadingCatalog }: { session: Session; data: Data; loadingCatalog: boolean }) {
  const [items, setItems] = useState<Item[]>([])
  const [input, setInput] = useState<Input>(blank)
  const [excluded, setExcluded] = useState('')
  const [deleting, setDeleting] = useState<Item | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [refresh, setRefresh] = useState(0)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    api<Item[]>('/api/planning/unavailability', { signal: controller.signal }, session.token)
      .then(rows => { setItems(rows); setLoading(false) })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh])
  function reload() { setLoading(true); setRefresh(x => x + 1) }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setError(''); setMessage(''); setBusy(true)
    try { await api('/api/planning/unavailability', { method: 'POST', body: JSON.stringify({ version: 0, input }) }, session.token); setInput(blank()); setExcluded(''); setMessage('Ограничение сохранено. Проверьте ранее созданные занятия.'); reload() }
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
      <p>{item.input.until ? `${item.input.date} – ${item.input.until} · ${(item.input.weekdays ?? []).map(day => weekdays[day - 1]).join(', ')}` : item.input.date} · {item.input.startsAt.slice(0, 5)}–{item.input.endsAt.slice(0, 5)} · {item.input.reason}</p>
      {!!item.input.excludedDates?.length && <p>Исключённые даты: {item.input.excludedDates.join(', ')}</p>}
      {canEdit && <button disabled={busy} onClick={() => setDeleting(item)}>Удалить ограничение №{item.id}</button>}
    </li>)}</ul></>}
    {deleting && <div className="card"><p>Удалить ограничение №{deleting.id}?</p><button disabled={busy} onClick={() => void remove()}>Подтвердить удаление ограничения</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
    {canEdit && <form className="card" onSubmit={save}><h3>Новое ограничение</h3><fieldset disabled={busy || loading || loadingCatalog}>
      <label htmlFor="unavailable-kind">Тип ресурса</label><select id="unavailable-kind" value={input.kind} onChange={e => setInput({ ...input, kind: e.target.value as Input['kind'], resourceId: 0, subgroup: 0 })}><option value="teachers">Преподаватель</option><option value="rooms">Аудитория</option><option value="groups">Группа</option></select>
      <label htmlFor="unavailable-resource">Ресурс</label><select id="unavailable-resource" required value={input.resourceId || ''} onChange={e => setInput({ ...input, resourceId: Number(e.target.value) })}><option value="">Выберите ресурс</option>{data[input.kind].map(x => <option key={x.id} value={x.id}>{x.name}</option>)}</select>
      {input.kind === 'groups' && <><label htmlFor="unavailable-subgroup">Подгруппа (0 — вся группа)</label><input id="unavailable-subgroup" type="number" min={0} max={100} required value={input.subgroup} onChange={e => setInput({ ...input, subgroup: Number(e.target.value) })} /></>}
      <label htmlFor="unavailable-date">Дата недоступности</label><input id="unavailable-date" type="date" min="2000-01-01" max="2100-12-31" required value={input.date} onChange={e => setInput({ ...input, date: e.target.value })} />
      <label className="check"><input type="checkbox" checked={input.until !== null} onChange={e => { setExcluded(''); setInput({ ...input, until: e.target.checked ? '' : null, weekdays: e.target.checked ? [] : null, excludedDates: e.target.checked ? [] : null }) }} />Повторять еженедельно</label>
      {input.until !== null && <><label htmlFor="unavailable-until">Последняя дата повторения</label><input id="unavailable-until" type="date" min={input.date || '2000-01-01'} max="2100-12-31" required value={input.until} onChange={e => setInput({ ...input, until: e.target.value })} />
        <fieldset><legend>Дни повторения недоступности</legend>{weekdays.map((day, index) => <label className="check" key={day}><input type="checkbox" checked={(input.weekdays ?? []).includes(index + 1)} onChange={e => setInput({ ...input, weekdays: e.target.checked ? [...(input.weekdays ?? []), index + 1] : (input.weekdays ?? []).filter(value => value !== index + 1) })} />{day}</label>)}</fieldset>
        <fieldset><legend>Исключения из недоступности</legend><label htmlFor="unavailable-excluded">Дата исключения</label><input id="unavailable-excluded" type="date" min={input.date} max={input.until || undefined} value={excluded} onChange={e => setExcluded(e.target.value)} /><button type="button" disabled={!excluded || (input.excludedDates ?? []).includes(excluded)} onClick={() => { setInput({ ...input, excludedDates: [...(input.excludedDates ?? []), excluded] }); setExcluded('') }}>Добавить исключение</button>
          <ul>{(input.excludedDates ?? []).map(date => <li key={date}>{date} <button type="button" onClick={() => setInput({ ...input, excludedDates: (input.excludedDates ?? []).filter(value => value !== date) })}>Убрать исключение {date}</button></li>)}</ul>
        </fieldset></>}
      <label htmlFor="unavailable-start">Начало недоступности</label><input id="unavailable-start" type="time" required value={input.startsAt} onChange={e => setInput({ ...input, startsAt: e.target.value })} />
      <label htmlFor="unavailable-end">Конец недоступности</label><input id="unavailable-end" type="time" required value={input.endsAt} onChange={e => setInput({ ...input, endsAt: e.target.value })} />
      <label htmlFor="unavailable-reason">Причина недоступности</label><input id="unavailable-reason" required maxLength={300} value={input.reason} onChange={e => setInput({ ...input, reason: e.target.value })} />
      <button type="submit" disabled={input.until !== null && !input.weekdays?.length}>Сохранить ограничение</button>
    </fieldset></form>}
  </details>
}
