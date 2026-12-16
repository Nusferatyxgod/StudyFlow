import { useEffect, useImperativeHandle, useRef, useState } from 'react'
import type { FormEvent, Ref } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'
import CatalogSearchPicker from './CatalogSearchPicker'
import type { PlannerStatus } from './PlannerStatusBar'

type PublicPair = { id: number; subject: string; teacher: string; room: string; date: string; startsAt: string; endsAt: string; replacementStatus?: string }
type Slot = Pick<PublicPair, 'date' | 'startsAt' | 'endsAt'>
type PublicSelection = { revision: number; rows: PublicPair[]; cancelled: PublicPair[] }
type Operation = 'add' | 'remove' | 'swap' | 'restore'
type Addition = Slot & { groupId: number; subjectId: number; teacherId: number; roomId: number; equipmentIds: number[] }
export type PublishedCorrectionHandle = { prepare: (draft: Addition) => void }
type Change = { revision: number; operation: Operation; lessonId?: number; otherLessonId?: number; lesson?: Addition; allowUnknownCapacity?: boolean }
const operationName = { add: 'Добавление пары', remove: 'Отмена пары', swap: 'Обмен двух пар', restore: 'Восстановление пары' }
const label = (slot: Slot) => `${slot.date.split('-').reverse().join('.')} · ${slot.startsAt}–${slot.endsAt}`
export default function PublishedCorrectionPanel({ data, session, onPublished, onStatus, ref }: {
  data: Data; session: Session; onPublished: () => void; onStatus: (status: PlannerStatus | null) => void; ref: Ref<PublishedCorrectionHandle>
}) {
  const { groups } = data
  const [group, setGroup] = useState(0)
  const [day, setDay] = useState('')
  const [selection, setSelection] = useState<PublicSelection | null>(null)
  const [pair, setPair] = useState<PublicPair | null>(null)
  const [slot, setSlot] = useState<Slot | null>(null)
  const [preview, setPreview] = useState<{ warnings: string[] } | null>(null)
  const [busyText, setBusy] = useState('')
  const busy = !!busyText
  const [message, setMessage] = useState<PlannerStatus | null>(null)
  const [error, setError] = useState('')
  const panel = useRef<HTMLDetailsElement>(null)
  const draftHandoff = useRef(false)
  const [operation, setOperation] = useState<Operation | null>(null)
  const [addition, setAddition] = useState<Addition | null>(null)
  const [allowUnknownCapacity, setAllowUnknownCapacity] = useState(false)
  const [otherGroup, setOtherGroup] = useState(0)
  const [otherDay, setOtherDay] = useState('')
  const [otherRows, setOtherRows] = useState<PublicPair[] | null>(null)
  const [otherPair, setOtherPair] = useState<PublicPair | null>(null)
  const [ready, setReady] = useState<{ change: Change; warnings: string[] } | null>(null)
  const eligibleTeachers = data.teachers.filter(teacher => teacher.subjectIds.includes(addition?.subjectId ?? 0))
  const validAddition = !!(addition?.subjectId && addition.roomId && addition.date && addition.startsAt && addition.endsAt &&
    addition.startsAt < addition.endsAt && eligibleTeachers.some(teacher => teacher.id === addition.teacherId))
  useEffect(() => {
    onStatus(error ? { kind: 'error', text: error } : busyText ? { kind: 'busy', text: busyText } : message)
  }, [busyText, error, message, onStatus])
  useEffect(() => {
    if (!addition || !draftHandoff.current) return
    draftHandoff.current = false
    const heading = panel.current?.querySelector<HTMLElement>('#published-operation-title')
    heading?.focus({ preventScroll: true })
    heading?.scrollIntoView({ block: 'start' })
  }, [addition])

  useImperativeHandle(ref, () => ({ prepare: (draft) => {
    if (busy) return
    const name = groups.find(item => item.id === draft.groupId)?.name
    if (!name) { setError('Группа черновика не найдена в справочнике.'); return }
    if (panel.current) {
      panel.current.open = true
      panel.current.querySelector('summary')?.focus({ preventScroll: true })
      panel.current.scrollIntoView({ block: 'start' })
    }
    setGroup(draft.groupId); setDay(draft.date); clearSearch()
    setError(''); setMessage(null); setBusy('Подготавливаем публикацию пары из черновика…')
    void findPairs(name, draft.date).then(result => {
      if (!result) throw new Error('Опубликованное расписание недоступно. Черновик не изменён.')
      draftHandoff.current = true
      setSelection(result); setOperation('add')
      setAddition({ ...draft, startsAt: draft.startsAt.slice(0, 5), endsAt: draft.endsAt.slice(0, 5), equipmentIds: draft.equipmentIds ?? [] })
      setMessage({ kind: 'info', text: 'Пара перенесена в форму. Проверьте её и подтвердите публикацию.' })
    }).catch(e => setError(errorMessage(e))).finally(() => setBusy(''))
  }}))

  function clearOther() { setOtherRows(null); setOtherPair(null); setReady(null) }
  function clearEditor() {
    setOperation(null); setAddition(null); setAllowUnknownCapacity(false); setPair(null); setSlot(null); setPreview(null); clearOther()
  }
  function clearSearch() { setSelection(null); clearEditor() }
  async function findPairs(name: string, date: string, requiredRevision?: number): Promise<PublicSelection | null> {
    const current = await api<PublicSelection>(`/api/planning/published-lessons?group=${encodeURIComponent(name)}&date=${date}`,
      { cache: 'no-store' }, session.token)
    if (!current.revision) return null
    if (requiredRevision !== undefined && current.revision !== requiredRevision) {
      throw new Error('Расписание обновилось. Снова найдите первую пару.')
    }
    return current
  }
  function beginChange(next: Operation, row?: PublicPair) {
    clearEditor(); setError(''); setMessage(null); setOperation(next)
    if (row) setPair(row)
    if (next === 'add') setAddition({ groupId: group, subjectId: 0, teacherId: 0, roomId: 0,
      date: day, startsAt: '09:00', endsAt: '10:30', equipmentIds: [] })
    if (next === 'swap') {
      setOtherGroup(group); setOtherDay(day)
      setOtherRows(selection?.rows.filter(item => item.id !== row?.id) ?? null)
    }
  }
  function editAddition(patch: Partial<Addition>) {
    setAddition(current => current ? { ...current, ...patch } : null)
    if ('roomId' in patch) setAllowUnknownCapacity(false)
    setReady(null)
  }
  async function findOther(event: FormEvent) {
    event.preventDefault()
    const name = groups.find(item => item.id === otherGroup)?.name
    if (!selection || !pair || !name || !otherDay || busy) return
    setBusy('Ищем вторую пару…'); setError(''); setMessage(null); clearOther()
    try {
      const result = await findPairs(name, otherDay, selection.revision)
      if (!result) throw new Error('Опубликованное расписание недоступно. Снова найдите первую пару.')
      setOtherRows(result.rows.filter(item => item.id !== pair.id))
      setMessage({ kind: 'info', text: 'Поиск второй пары завершён.' })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy('') }
  }
  async function previewChange() {
    if (!selection || busy || !operation) return
    const base = { revision: selection.revision, operation }
    const change: Change | null = operation === 'add'
      ? validAddition && addition ? { ...base, lesson: addition, ...(allowUnknownCapacity ? { allowUnknownCapacity: true } : {}) } : null
      : pair && (operation === 'remove' || operation === 'restore') ? { ...base, lessonId: pair.id }
      : pair && otherPair && pair.id !== otherPair.id ? { ...base, lessonId: pair.id, otherLessonId: otherPair.id } : null
    if (!change) return
    setBusy('Проверяем изменение расписания…'); setError(''); setMessage(null); setReady(null)
    try {
      const result = await api<{ revision: number; warnings: string[] }>('/api/planning/published-changes/preview',
        { method: 'POST', body: JSON.stringify(change) }, session.token)
      if (result.revision !== change.revision) throw new Error('Расписание обновилось. Повторите поиск.')
      setReady({ change, warnings: result.warnings })
      setMessage({ kind: 'info', text: 'Проверка завершена. Проверьте детали и подтвердите изменение.' })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy('') }
  }
  async function confirmChange() {
    if (!ready || busy) return
    setBusy('Публикуем изменение…'); setError(''); setMessage(null)
    try {
      const result = await api<{ revision: number; message: string }>('/api/planning/published-changes/confirm',
        { method: 'POST', body: JSON.stringify(ready.change) }, session.token)
      setMessage({ kind: 'success', text: result.message })
      clearSearch()
    } catch (e) { setError(errorMessage(e)); setReady(null) }
    finally { onPublished(); setBusy('') }
  }
  async function load(event: FormEvent) {
    event.preventDefault()
    const name = groups.find(item => item.id === group)?.name
    if (!name || !day) return
    setBusy('Ищем пары в расписании…'); setError(''); setMessage(null); clearSearch()
    try {
      const result = await findPairs(name, day)
      if (result) setSelection(result)
      setMessage({ kind: 'info', text: result ? `Найдено пар: ${result.rows.length}.` : 'Опубликованного расписания пока нет.' })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy('') }
  }
  async function check(event: FormEvent) {
    event.preventDefault()
    if (!selection || !pair || !slot || busy) return
    setBusy('Проверяем перенос пары…'); setError(''); setMessage(null); setPreview(null)
    try {
      const result = await api<{ revision: number; warnings: string[] }>(`/api/planning/published-lessons/${pair.id}/move-preview`, {
        method: 'POST', body: JSON.stringify({ ...slot, revision: selection.revision }),
      }, session.token)
      if (result.revision !== selection.revision) throw new Error('Расписание обновилось. Повторите поиск.')
      setPreview(result)
      setMessage({ kind: 'info', text: 'Перенос проверен. Подтвердите публикацию, если всё верно.' })
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy('') }
  }
  async function publish() {
    if (!selection || !pair || !slot || !preview || busy) return
    setBusy('Публикуем перенос пары…'); setError(''); setMessage(null)
    try {
      await api(`/api/planning/published-lessons/${pair.id}/move`, {
        method: 'PUT', body: JSON.stringify({ ...slot, revision: selection.revision }),
      }, session.token)
      setMessage({ kind: 'success', text: 'Пара перенесена. Остальное расписание не менялось.' })
      setSelection(null); setPair(null); setSlot(null); setPreview(null)
    } catch (e) {
      setError(errorMessage(e)); setPreview(null)
    } finally { onPublished(); setBusy('') }
  }
  function change(slot: Slot) { setSlot(slot); setPreview(null) }
  return <details className="card planning-option" id="published-correction" ref={panel}>
    <summary><span className="option-copy"><strong>Перенести опубликованную пару</strong><small>Перенос, добавление, отмена и обмен пар без пересчёта.</small></span></summary>
    <p>Найдите пару по группе и дате. Изменение увидят студенты только после подтверждения.</p>
    <form onSubmit={load}>
      <CatalogSearchPicker id="published-group" label="Группа опубликованной пары" value={group} options={groups} disabled={busy}
        placeholder="Введите название группы" onChange={value => { setGroup(value); clearSearch() }} />
      <label htmlFor="published-date">Текущая дата пары</label>
      <input id="published-date" type="date" value={day} min="2000-01-01" max="2100-12-31" required disabled={busy}
        onChange={e => { setDay(e.target.value); clearSearch() }} />
      <button type="submit" disabled={!group || !day || busy}>Найти пары</button>
    </form>
    {selection && <button type="button" disabled={busy} onClick={() => beginChange('add')}>Добавить пару на эту дату</button>}
    {selection && (selection.rows.length === 0 ? <p>У этой группы на выбранную дату нет опубликованных пар.</p> :
      <ul className="catalog-list">{selection.rows.map(row => <li className="card" key={row.id}>
        <strong>{row.subject}</strong><p>{label(row)} · {row.teacher || 'Преподаватель не указан'} · {row.room || 'Аудитория не указана'}</p>
        <button type="button" disabled={busy} onClick={() => {
          clearEditor(); setMessage(null); setPair(row); setSlot({ date: row.date, startsAt: row.startsAt, endsAt: row.endsAt }); setPreview(null); setError('')
        }}>Перенести пару</button>
        <button type="button" disabled={busy} onClick={() => beginChange('remove', row)}>Отменить пару</button>
        <button type="button" disabled={busy} onClick={() => beginChange('swap', row)}>Обменять с другой парой</button>
      </li>)}</ul>)}
    {!!selection?.cancelled.length && <section aria-label="Отменённые рабочие пары">
      <h3>Отменённые пары на эту дату</h3>
      <ul className="catalog-list">{selection.cancelled.map(row => <li className="card" key={row.id}>
        <strong>{row.subject}</strong><p>{label(row)} · {row.teacher || 'Преподаватель не указан'} · {row.room || 'Аудитория не указана'}</p>
        <button type="button" disabled={busy} onClick={() => beginChange('restore', row)}>Восстановить пару</button>
      </li>)}</ul>
    </section>}
    {!operation && pair && slot && <form className="card" onSubmit={check}>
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
    {operation && <section className="card" aria-labelledby="published-operation-title">
      <h3 id="published-operation-title" tabIndex={-1}>{operationName[operation]}</h3>
      {pair && <p>Пара: {pair.subject} · {label(pair)} · {pair.room || 'Аудитория не указана'}</p>}
      {operation === 'add' && addition && <fieldset disabled={busy}>
        <legend>Для группы {groups.find(item => item.id === addition.groupId)?.name}</legend>
        <CatalogSearchPicker id="published-add-subject" label="Дисциплина добавляемой пары" value={addition.subjectId}
          options={data.subjects} placeholder="Введите название или код" onChange={subjectId => {
            if (subjectId !== addition.subjectId) editAddition({ subjectId, teacherId: 0 })
          }} />
        <CatalogSearchPicker id="published-add-teacher" label="Преподаватель добавляемой пары" value={addition.teacherId}
          options={eligibleTeachers} disabled={!addition.subjectId} placeholder={addition.subjectId ? 'Введите фамилию' : 'Сначала выберите дисциплину'}
          onChange={teacherId => editAddition({ teacherId })} />
        {!!addition.subjectId && !eligibleTeachers.length && <p>Нет преподавателей, закреплённых за дисциплиной. Добавьте назначение в <a href="/catalog" target="_blank" rel="noopener noreferrer">справочниках</a>.</p>}
        <CatalogSearchPicker id="published-add-room" label="Аудитория добавляемой пары" value={addition.roomId}
          options={data.rooms} placeholder="Введите номер или название" onChange={roomId => editAddition({ roomId })} />
        <label htmlFor="published-add-date">Дата добавляемой пары</label>
        <input id="published-add-date" type="date" min="2000-01-01" max="2100-12-31" required value={addition.date}
          onChange={e => editAddition({ date: e.target.value })} />
        <label htmlFor="published-add-start">Начало добавляемой пары</label>
        <input id="published-add-start" type="time" required value={addition.startsAt} onChange={e => editAddition({ startsAt: e.target.value })} />
        <label htmlFor="published-add-end">Окончание добавляемой пары</label>
        <input id="published-add-end" type="time" required value={addition.endsAt} onChange={e => editAddition({ endsAt: e.target.value })} />
        <label className="check"><input type="checkbox" checked={allowUnknownCapacity} aria-describedby="published-add-capacity-help"
          onChange={event => { setAllowUnknownCapacity(event.target.checked); setReady(null) }} />
          Если вместимость или размер группы неизвестны, подтверждаю: я проверил, что мест хватит.</label>
        <p id="published-add-capacity-help">Если по известным данным мест не хватает, добавить пару нельзя. Проверка оборудования не меняется.</p>
        <fieldset><legend>Оборудование добавляемой пары</legend>
          {!data.equipment.length && <p>В справочнике пока нет оборудования. Если оно нужно, сначала добавьте его в справочники.</p>}
          {data.equipment.map(item => <label className="check" key={item.id}><input type="checkbox" checked={addition.equipmentIds.includes(item.id)}
            onChange={() => editAddition({ equipmentIds: addition.equipmentIds.includes(item.id) ? addition.equipmentIds.filter(id => id !== item.id) : [...addition.equipmentIds, item.id] })} />{item.name}</label>)}
        </fieldset>
      </fieldset>}
      {operation === 'swap' && <div>
        <form onSubmit={findOther}>
          <CatalogSearchPicker id="published-swap-group" label="Группа второй пары" value={otherGroup} options={groups} disabled={busy}
            placeholder="Введите название группы" onChange={id => { setOtherGroup(id); clearOther() }} />
          <label htmlFor="published-swap-date">Дата второй пары</label>
          <input id="published-swap-date" type="date" min="2000-01-01" max="2100-12-31" required disabled={busy} value={otherDay}
            onChange={e => { setOtherDay(e.target.value); clearOther() }} />
          <button type="submit" disabled={!otherGroup || !otherDay || busy}>Найти вторую пару</button>
        </form>
        {otherRows && (otherRows.length ? <ul className="catalog-list">{otherRows.map(row => <li className="card" key={row.id}>
          <strong>{row.subject}</strong><p>{label(row)} · {row.teacher || 'Преподаватель не указан'} · {row.room || 'Аудитория не указана'}</p>
          <button type="button" disabled={busy} aria-pressed={otherPair?.id === row.id}
            onClick={() => { setOtherPair(row); setReady(null) }}>Выбрать второй: {row.subject} · {row.startsAt}</button>
        </li>)}</ul> : <p>На эту дату нет другой опубликованной пары.</p>)}
      </div>}
      <div className="actions">
        <button type="button" disabled={busy || !!ready || (operation === 'swap' && !otherPair) || (operation === 'add' && !validAddition)}
          onClick={() => void previewChange()}>Посмотреть: {operationName[operation].toLocaleLowerCase('ru')}</button>
        <button type="button" disabled={busy} onClick={() => { clearEditor(); setError('') }}>Не менять расписание</button>
      </div>
      {ready && <div role="group" aria-label="Подтверждение точечной правки">
        {operation === 'add' && addition && <p>Будет добавлена пара: {data.subjects.find(x => x.id === addition.subjectId)?.name} · {label(addition)} · {data.rooms.find(x => x.id === addition.roomId)?.name}.</p>}
        {operation === 'remove' && pair && <p>В расписании будет отменена только эта пара: {pair.subject} · {label(pair)}.</p>}
        {operation === 'restore' && pair && <p>Будет восстановлена пара: {pair.subject} · {label(pair)} · {pair.room || 'Аудитория не указана'}.</p>}
        {operation === 'swap' && pair && otherPair && <><p>{pair.subject}: {label(pair)} → {label(otherPair)}.</p><p>{otherPair.subject}: {label(otherPair)} → {label(pair)}.</p></>}
        <p>Другие пары останутся без изменений.</p>
        {ready.warnings.map(warning => <p role="note" key={warning}>{warning}</p>)}
        <button type="button" disabled={busy} onClick={() => void confirmChange()}>Подтвердить: {operationName[operation].toLocaleLowerCase('ru')}</button>
      </div>}
    </section>}
  </details>
}
