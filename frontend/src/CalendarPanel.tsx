import { useEffect, useImperativeHandle, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Session } from './CatalogPanel'
import type { SourceEditorProps } from './PlanningPanel'

type Slot = { weekday: number; startsAt: string; endsAt: string }
type Week = { start: string; label: string }
type Input = { name: string; from: string; to: string; slots: Slot[]; excludedDates: string[]; weeks: Week[] | null }
type Item = { id: number; version: number; input: Input }
const weekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье']
const blank = (): Input => ({ name: '', from: '', to: '', slots: [], excludedDates: [], weeks: [] })
export default function CalendarPanel({ session, ref, onChanged, onReturn }: SourceEditorProps & { session: Session }) {
  const [items, setItems] = useState<Item[]>([])
  const [input, setInput] = useState<Input>(blank)
  const [slot, setSlot] = useState<Slot>({ weekday: 1, startsAt: '', endsAt: '' })
  const [excluded, setExcluded] = useState('')
  const [week, setWeek] = useState<Week>({ start: '', label: '' })
  const [bulkStart, setBulkStart] = useState('')
  const [bulkEnd, setBulkEnd] = useState('')
  const [bulkFirst, setBulkFirst] = useState('')
  const [bulkSecond, setBulkSecond] = useState('')
  const [bulkPreview, setBulkPreview] = useState<Week[] | null>(null)
  const [bulkError, setBulkError] = useState('')
  const [editing, setEditing] = useState<Item | null>(null)
  const [deleting, setDeleting] = useState<Item | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [refresh, setRefresh] = useState(0)
  const details = useRef<HTMLDetailsElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useImperativeHandle(ref, () => ({
    open(id) {
      const item = items.find(row => row.id === id)
      if (!item || busy || loading || !canEdit) return false
      if (editing?.id !== id) edit(item)
      if (details.current) details.current.open = true
      requestAnimationFrame(() => heading.current?.focus())
      return true
    },
  }))
  useEffect(() => {
    const controller = new AbortController()
    api<Item[]>('/api/planning/calendars', { signal: controller.signal }, session.token).then(rows => { setItems(rows); setLoading(false) })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh])
  function reload() { setLoading(true); setRefresh(x => x + 1) }
  function reset() { setInput(blank()); setEditing(null); setDeleting(null); setSlot({ weekday: 1, startsAt: '', endsAt: '' }); setExcluded(''); setWeek({ start: '', label: '' }); setBulkStart(''); setBulkEnd(''); setBulkFirst(''); setBulkSecond(''); setBulkPreview(null); setBulkError('') }
  function edit(item: Item) {
    reset()
    setEditing(item); setInput(item.input); setError(''); setMessage('')
  }
  function previewWeeks() {
    setBulkError(''); setBulkPreview(null)
    const parse = (value: string) => /^\d{4}-\d{2}-\d{2}$/.test(value) ? new Date(`${value}T00:00:00Z`) : new Date(NaN)
    const start = parse(bulkStart), end = parse(bulkEnd), from = parse(input.from), to = parse(input.to)
    if ([start, end, from, to].some(d => !Number.isFinite(d.getTime())) || start.getUTCDay() !== 1 || end.getUTCDay() !== 1 || start > end ||
      start.getTime() < from.getTime() - 6 * 86400000 || end > to || (end.getTime() - start.getTime()) / 604800000 > 109 ||
      !bulkFirst.trim() || !bulkSecond.trim() || bulkFirst.trim().toLowerCase() === bulkSecond.trim().toLowerCase()) {
      setBulkError('Укажите период календаря, два разных названия и понедельники в пределах периода, не более 110 недель.'); return
    }
    const rows: Week[] = []
    for (let time = start.getTime(), index = 0; time <= end.getTime(); time += 604800000, index++) rows.push({ start: new Date(time).toISOString().slice(0, 10), label: (index % 2 === 0 ? bulkFirst : bulkSecond).trim() })
    setBulkPreview(rows)
  }
  const bulkConflicts = bulkPreview?.filter(w => (input.weeks ?? []).some(existing => existing.start === w.start && existing.label.trim().toLowerCase() !== w.label.toLowerCase())) ?? []
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setError(''); setMessage(''); setBusy(true)
    try { await api(`/api/planning/calendars${editing ? `/${editing.id}` : ''}`, { method: editing ? 'PUT' : 'POST', body: JSON.stringify({ version: editing?.version ?? 0, input }) }, session.token); reset(); setMessage('Календарь сохранён. Расписание не изменено.'); reload(); onChanged() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function remove() {
    if (!deleting) return
    setError(''); setMessage(''); setBusy(true)
    try { await api(`/api/planning/calendars/${deleting.id}?version=${deleting.version}`, { method: 'DELETE' }, session.token); reset(); setMessage('Календарь удалён.'); reload(); onChanged() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  return <details ref={details} className="card planning-option"><summary><span className="option-icon" aria-hidden="true">02</span><span className="option-copy"><strong>Учебный календарь</strong><small>Задайте период, дни и время занятий.</small></span></summary>
    <p>Задайте учебные дни, интервалы и исключённые даты. Дни и звонки не заполняются автоматически. Календарь используется в расчёте по нагрузке и не влияет на ручной редактор.</p>
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем календари…' : message}</p>
    <button disabled={busy || loading} onClick={reload}>Обновить календари</button>
    {!loading && <><p>Календарей: {items.length}</p><ul className="catalog-list">{items.map(item => <li className="card" key={item.id}><h3>{item.input.name}</h3>
      <p>{item.input.from} – {item.input.to} · интервалов: {item.input.slots.length} · исключённых дат: {item.input.excludedDates.length}</p>
      <details><summary>Интервалы и исключения</summary>{item.input.slots.map((s, i) => <p key={i}>{weekdays[s.weekday - 1]}: {s.startsAt.slice(0, 5)}–{s.endsAt.slice(0, 5)}</p>)}<p>Исключённые даты: {item.input.excludedDates.join(', ') || 'нет'}</p><p>Разметка недель: {(item.input.weeks ?? []).map(w => `${w.start} — ${w.label}`).join('; ') || 'не задана'}</p></details>
      {canEdit && <div className="actions"><button disabled={busy} onClick={() => edit(item)}>Изменить календарь №{item.id}</button><button disabled={busy} onClick={() => setDeleting(item)}>Удалить календарь №{item.id}</button></div>}
    </li>)}</ul></>}
    {deleting && <div className="card"><p>Удалить календарь №{deleting.id}?</p><button disabled={busy} onClick={() => void remove()}>Подтвердить удаление календаря</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
    {canEdit && <form className="card calendar-form" onSubmit={save}><div className="calendar-form-heading"><div><p className="section-kicker">НАСТРОЙКА КАЛЕНДАРЯ</p><h3 ref={heading} tabIndex={-1}>{editing ? `Изменение календаря №${editing.id}` : 'Новый календарь'}</h3><p>Задайте период и время занятий. Исключения и типы недель добавляйте при необходимости.</p></div><span className="calendar-badge">Черновик формы</span></div><fieldset disabled={busy || loading}>
      <section className="calendar-section" aria-labelledby="calendar-period-title"><div className="calendar-section-heading"><span>01</span><div><h4 id="calendar-period-title">Учебный период</h4><p>Назовите календарь и укажите даты его действия.</p></div></div><div className="calendar-grid calendar-period-grid">
      <div><label htmlFor="calendar-name">Название календаря</label><input id="calendar-name" placeholder="Например, осенний семестр" required maxLength={150} value={input.name} onChange={e => setInput({ ...input, name: e.target.value })} /></div>
      <div><label htmlFor="calendar-from">Начало учебного периода</label><input id="calendar-from" type="date" min="2000-01-01" max="2100-12-31" required value={input.from} onChange={e => { setBulkPreview(null); setInput({ ...input, from: e.target.value }) }} /></div>
      <div><label htmlFor="calendar-to">Конец учебного периода</label><input id="calendar-to" type="date" min="2000-01-01" max="2100-12-31" required value={input.to} onChange={e => { setBulkPreview(null); setInput({ ...input, to: e.target.value }) }} /></div></div></section>
      <fieldset className="calendar-section"><legend>02 · Еженедельные интервалы</legend><p className="calendar-hint">Добавьте время, в которое могут проходить занятия, для каждого нужного дня недели.</p><div className="calendar-grid calendar-slot-grid"><div><label htmlFor="calendar-weekday">День недели</label><select id="calendar-weekday" value={slot.weekday} onChange={e => setSlot({ ...slot, weekday: Number(e.target.value) })}>{weekdays.map((name, i) => <option value={i + 1} key={name}>{name}</option>)}</select></div>
        <div><label htmlFor="calendar-start">Начало интервала</label><input id="calendar-start" type="time" value={slot.startsAt} onChange={e => setSlot({ ...slot, startsAt: e.target.value })} /></div>
        <div><label htmlFor="calendar-end">Конец интервала</label><input id="calendar-end" type="time" value={slot.endsAt} onChange={e => setSlot({ ...slot, endsAt: e.target.value })} /></div></div>
        <button type="button" disabled={!slot.startsAt || !slot.endsAt || slot.startsAt >= slot.endsAt} onClick={() => { setInput({ ...input, slots: [...input.slots, slot] }); setSlot({ ...slot, startsAt: '', endsAt: '' }) }}>Добавить интервал</button>
        {input.slots.length === 0 && <p className="calendar-empty">Интервалов пока нет. Для сохранения добавьте хотя бы один.</p>}
        <ul className="calendar-entries">{input.slots.map((s, i) => <li key={i}><span>{weekdays[s.weekday - 1]} · {s.startsAt.slice(0, 5)}–{s.endsAt.slice(0, 5)}</span> <button type="button" onClick={() => setInput({ ...input, slots: input.slots.filter((_, index) => index !== i) })}>Убрать интервал {i + 1}</button></li>)}</ul>
      </fieldset>
      <fieldset className="calendar-section"><legend>03 · Исключённые даты <span className="calendar-optional">необязательно</span></legend><p className="calendar-hint">Добавьте дни, когда занятия не проводятся, например праздники.</p><label htmlFor="calendar-excluded">Дата без занятий</label><div className="calendar-inline"><input id="calendar-excluded" type="date" value={excluded} onChange={e => setExcluded(e.target.value)} /><button type="button" disabled={!excluded || input.excludedDates.includes(excluded)} onClick={() => { setInput({ ...input, excludedDates: [...input.excludedDates, excluded] }); setExcluded('') }}>Добавить исключённую дату</button></div>
        <ul>{input.excludedDates.map(date => <li key={date}>{date} <button type="button" onClick={() => setInput({ ...input, excludedDates: input.excludedDates.filter(d => d !== date) })}>Убрать дату {date}</button></li>)}</ul>
      </fieldset>
      <fieldset className="calendar-section"><legend>04 · Явные типы недель <span className="calendar-optional">необязательно</span></legend><p className="calendar-hint">Укажите понедельник и название для каждой нужной недели. Верхняя и нижняя недели автоматически не определяются.</p>
        <label htmlFor="calendar-week-start">Понедельник недели</label><input id="calendar-week-start" type="date" value={week.start} onChange={e => setWeek({ ...week, start: e.target.value })} />
        <label htmlFor="calendar-week-label">Название типа недели</label><input id="calendar-week-label" maxLength={100} value={week.label} onChange={e => setWeek({ ...week, label: e.target.value })} placeholder="Например, верхняя" />
        <button type="button" disabled={!week.start || !week.label.trim() || (input.weeks ?? []).some(w => w.start === week.start)} onClick={() => { setInput({ ...input, weeks: [...(input.weeks ?? []), { start: week.start, label: week.label.trim() }] }); setWeek({ start: '', label: '' }) }}>Добавить тип недели</button>
        <ul>{(input.weeks ?? []).map(w => <li key={w.start}>{w.start} · {w.label} <button type="button" onClick={() => setInput({ ...input, weeks: (input.weeks ?? []).filter(x => x.start !== w.start) })}>Убрать тип недели {w.start}</button></li>)}</ul>
        <details><summary>Заполнить чередование по выбранной неделе</summary><p>Назначьте первый и второй тип явно. Полученный список можно проверить до добавления в форму; ISO-чётность не используется.</p>
          <label htmlFor="bulk-week-start">Первый понедельник чередования</label><input id="bulk-week-start" type="date" value={bulkStart} onChange={e => { setBulkStart(e.target.value); setBulkPreview(null); setBulkError('') }} />
          <label htmlFor="bulk-week-end">Последний понедельник чередования</label><input id="bulk-week-end" type="date" value={bulkEnd} onChange={e => { setBulkEnd(e.target.value); setBulkPreview(null); setBulkError('') }} />
          <label htmlFor="bulk-week-first">Тип первой недели</label><input id="bulk-week-first" maxLength={100} value={bulkFirst} onChange={e => { setBulkFirst(e.target.value); setBulkPreview(null); setBulkError('') }} />
          <label htmlFor="bulk-week-second">Тип следующей недели</label><input id="bulk-week-second" maxLength={100} value={bulkSecond} onChange={e => { setBulkSecond(e.target.value); setBulkPreview(null); setBulkError('') }} />
          <button type="button" onClick={previewWeeks}>Посмотреть чередование недель</button>
          {bulkError && <p role="alert" className="error">{bulkError}</p>}
          {bulkPreview && <div><p>Предпросмотр: {bulkPreview.length} недель. Уже заданные одинаково сохраняются; другие существующие значения не перезаписываются.</p><ul>{bulkPreview.map(w => <li key={w.start}>{w.start} · {w.label}</li>)}</ul>
            {!!bulkConflicts.length && <p role="alert">Есть несовпадающая разметка: {bulkConflicts.map(w => w.start).join(', ')}. Сначала исправьте её вручную.</p>}
            <button type="button" disabled={!!bulkConflicts.length} onClick={() => { const existing = new Set((input.weeks ?? []).map(w => w.start)); setInput({ ...input, weeks: [...(input.weeks ?? []), ...bulkPreview.filter(w => !existing.has(w.start))] }); setBulkPreview(null); setBulkError('') }}>Добавить чередование в форму</button>
          </div>}
        </details>
      </fieldset>
      <div className="calendar-save"><p>Сохранение календаря не меняет опубликованное расписание.</p><div className="actions"><button type="submit" disabled={!input.slots.length}>Сохранить календарь</button>{editing && <button type="button" onClick={reset}>Отменить изменение календаря</button>}</div></div>
    </fieldset>
      {onReturn && <button type="button" disabled={busy} onClick={onReturn}>Вернуться к проверке данных</button>}
    </form>}
  </details>
}
