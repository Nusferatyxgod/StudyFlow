import { useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'
import CatalogSearchPicker from './CatalogSearchPicker'

type PublicPair = { id: number; subject: string; teacher: string; room: string; date: string; startsAt: string; endsAt: string; replacementStatus?: string }
type Slot = Pick<PublicPair, 'date' | 'startsAt' | 'endsAt'>
const label = (slot: Slot) => `${slot.date.split('-').reverse().join('.')} · ${slot.startsAt}–${slot.endsAt}`
export default function PublishedCorrectionPanel({ groups, session, onPublished }: {
  groups: Data['groups']; session: Session; onPublished: () => void
}) {
  const [group, setGroup] = useState(0)
  const [day, setDay] = useState('')
  const [selection, setSelection] = useState<{ revision: number; rows: PublicPair[] } | null>(null)
  const [pair, setPair] = useState<PublicPair | null>(null)
  const [slot, setSlot] = useState<Slot | null>(null)
  const [preview, setPreview] = useState<{ warnings: string[] } | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  async function load(event: FormEvent) {
    event.preventDefault()
    const name = groups.find(item => item.id === group)?.name
    if (!name || !day) return
    setBusy(true); setError(''); setMessage(''); setSelection(null); setPair(null); setSlot(null); setPreview(null)
    try {
      const first = await api<{ revision: number }>('/api/public/version', { cache: 'no-store' })
      if (!first.revision) { setMessage('Опубликованного расписания пока нет.'); return }
      const rows = await api<PublicPair[]>(`/api/public/schedule?group=${encodeURIComponent(name)}`, { cache: 'no-store' })
      const last = await api<{ revision: number }>('/api/public/version', { cache: 'no-store' })
      if (first.revision !== last.revision) { setError('Расписание обновилось. Повторите поиск пары.'); return }
      setSelection({ revision: last.revision, rows: rows.filter(row => row.date === day && row.replacementStatus !== 'cancelled') })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function check(event: FormEvent) {
    event.preventDefault()
    if (!selection || !pair || !slot || busy) return
    setBusy(true); setError(''); setMessage(''); setPreview(null)
    try {
      setPreview(await api<{ warnings: string[] }>(`/api/planning/published-lessons/${pair.id}/move-preview`, {
        method: 'POST', body: JSON.stringify({ ...slot, revision: selection.revision }),
      }, session.token))
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function publish() {
    if (!selection || !pair || !slot || !preview || busy) return
    setBusy(true); setError(''); setMessage('')
    try {
      await api(`/api/planning/published-lessons/${pair.id}/move`, {
        method: 'PUT', body: JSON.stringify({ ...slot, revision: selection.revision }),
      }, session.token)
      setMessage('Пара перенесена. Остальное расписание не менялось.')
      setSelection(null); setPair(null); setSlot(null); setPreview(null)
    } catch (e) {
      setError(errorMessage(e)); setPreview(null)
    } finally { onPublished(); setBusy(false) }
  }
  function change(slot: Slot) { setSlot(slot); setPreview(null) }
  return <details className="card planning-option" id="published-correction">
    <summary><span className="option-copy"><strong>Перенести опубликованную пару</strong><small>Поменяйте дату или время одной пары без пересчёта.</small></span></summary>
    <p>Найдите пару по группе и дате. Изменение увидят студенты только после подтверждения.</p>
    <form onSubmit={load}>
      <CatalogSearchPicker id="published-group" label="Группа опубликованной пары" value={group} options={groups} disabled={busy}
        placeholder="Введите название группы" onChange={value => { setGroup(value); setSelection(null); setPair(null); setPreview(null) }} />
      <label htmlFor="published-date">Текущая дата пары</label>
      <input id="published-date" type="date" value={day} min="2000-01-01" max="2100-12-31" required disabled={busy}
        onChange={e => { setDay(e.target.value); setSelection(null); setPair(null); setPreview(null) }} />
      <button type="submit" disabled={!group || !day || busy}>Найти пары</button>
    </form>
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status">{busy ? 'Проверяю расписание…' : message}</p>
    {selection && (selection.rows.length === 0 ? <p>У этой группы на выбранную дату нет опубликованных пар.</p> :
      <ul className="catalog-list">{selection.rows.map(row => <li className="card" key={row.id}>
        <strong>{row.subject}</strong><p>{label(row)} · {row.teacher || 'Преподаватель не указан'} · {row.room || 'Аудитория не указана'}</p>
        <button type="button" disabled={busy} onClick={() => {
          setPair(row); setSlot({ date: row.date, startsAt: row.startsAt, endsAt: row.endsAt }); setPreview(null); setError('')
        }}>Перенести пару</button>
      </li>)}</ul>)}
    {pair && slot && <form className="card" onSubmit={check}>
      <h3>{pair.subject}</h3>
      <label htmlFor="published-new-date">Новая дата</label><input id="published-new-date" type="date" required min="2000-01-01" max="2100-12-31" value={slot.date} disabled={busy} onChange={e => change({ ...slot, date: e.target.value })} />
      <label htmlFor="published-new-start">Новое начало</label><input id="published-new-start" type="time" required value={slot.startsAt} disabled={busy} onChange={e => change({ ...slot, startsAt: e.target.value })} />
      <label htmlFor="published-new-end">Новое окончание</label><input id="published-new-end" type="time" required value={slot.endsAt} disabled={busy} onChange={e => change({ ...slot, endsAt: e.target.value })} />
      <div className="actions"><button type="submit" disabled={busy || !!preview || !slot.date || !slot.startsAt || !slot.endsAt || slot.startsAt >= slot.endsAt || label(slot) === label(pair)}>Посмотреть изменение</button>
        <button type="button" disabled={busy} onClick={() => { setPair(null); setSlot(null); setPreview(null) }}>Отмена</button></div>
      {preview && <div role="group" aria-label="Подтверждение переноса">
        <p>Было: {label(pair)}. Станет: {label(slot)}. Изменится только эта пара.</p>
        {preview.warnings.map(warning => <p role="note" key={warning}>{warning}</p>)}
        <button type="button" disabled={busy} onClick={() => void publish()}>Опубликовать перенос одной пары</button>
      </div>}
    </form>}
  </details>
}