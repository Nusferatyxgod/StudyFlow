import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { api, ApiError, errorMessage } from './api'
import PlanningPanel from './PlanningPanel'

type Kind = 'rooms' | 'groups' | 'teachers' | 'subjects' | 'equipment'
type Entry = { id: number; name: string; capacity: number | null; roomType: string | null; studentCount: number | null; code: string | null; equipmentIds: number[]; subjectIds: number[] }
export type Data = Record<Kind, Entry[]>
type User = { id: number; login: string; displayName: string; role: string; expiresAt: string }
export type Session = { token: string; user: User }
type Draft = { name: string; capacity: string; roomType: string; studentCount: string; code: string; equipmentIds: number[]; subjectIds: number[] }
const kinds: Kind[] = ['rooms', 'groups', 'teachers', 'subjects', 'equipment']
const labels: Record<Kind, string> = { rooms: 'Аудитории', groups: 'Группы', teachers: 'Преподаватели', subjects: 'Дисциплины', equipment: 'Оборудование' }
const emptyData: Data = { rooms: [], groups: [], teachers: [], subjects: [], equipment: [] }
function blank(): Draft { return { name: '', capacity: '30', roomType: 'Лекционная', studentCount: '20', code: '', equipmentIds: [], subjectIds: [] } }

export default function CatalogPanel() {
  const [session, setSession] = useState<Session | null>(null)
  const [section, setSection] = useState<'catalog' | 'planning'>('catalog')
  const [login, setLogin] = useState('')
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [data, setData] = useState<Data>(emptyData)
  const [kind, setKind] = useState<Kind>('rooms')
  const [draft, setDraft] = useState<Draft>(blank)
  const [editing, setEditing] = useState<number | null>(null)
  const [deleting, setDeleting] = useState<Entry | null>(null)
  const [refresh, setRefresh] = useState(0)
  const canEdit = session?.user.role === 'dispatcher' || session?.user.role === 'admin'
  useEffect(() => {
    if (!session) return
    const controller = new AbortController()
    Promise.all(kinds.map(async k => [k, await api<Entry[]>(`/api/catalog/${k}`, { signal: controller.signal }, session.token)] as const))
      .then(entries => { setData(Object.fromEntries(entries) as Data); setLoading(false) })
      .catch(e => {
        if (controller.signal.aborted) return
        setLoading(false); setError(errorMessage(e))
        if (e instanceof ApiError && e.status === 401) setSession(null)
      })
    return () => controller.abort()
  }, [session, refresh])
  function reset() { setDraft(blank()); setEditing(null); setDeleting(null) }
  function reload() { setLoading(true); setError(''); setRefresh(value => value + 1) }
  function failure(e: unknown) {
    setError(errorMessage(e))
    if (e instanceof ApiError && e.status === 401) { setSession(null); setData(emptyData); reset() }
  }
  async function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<Session>('/api/auth/login', { method: 'POST', body: JSON.stringify({ login, password }) })
      setPassword(''); setLoading(true); setSession(result); reset()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  async function signOut() {
    if (!session) return
    setBusy(true); setError('')
    try {
      await api('/api/auth/logout', { method: 'POST' }, session.token)
      setSession(null); setData(emptyData); setMessage('Вы вышли из системы.'); reset()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); if (!session) return
    setBusy(true); setError(''); setMessage('')
    const input = {
      name: draft.name,
      ...(kind === 'rooms' ? { capacity: Number(draft.capacity), roomType: draft.roomType, equipmentIds: draft.equipmentIds } : {}),
      ...(kind === 'groups' ? { studentCount: Number(draft.studentCount) } : {}),
      ...(kind === 'subjects' ? { code: draft.code } : {}),
      ...(kind === 'teachers' ? { subjectIds: draft.subjectIds } : {}),
    }
    try {
      await api(`/api/catalog/${kind}${editing === null ? '' : `/${editing}`}`, { method: editing === null ? 'POST' : 'PUT', body: JSON.stringify(input) }, session.token)
      setMessage(editing === null ? 'Запись добавлена.' : 'Изменения сохранены.'); reset(); reload()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  async function remove() {
    if (!session || !deleting) return
    setBusy(true); setError(''); setMessage('')
    try {
      await api(`/api/catalog/${kind}/${deleting.id}`, { method: 'DELETE' }, session.token)
      setMessage('Запись удалена.'); reset(); reload()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  function edit(entry: Entry) {
    setEditing(entry.id); setDeleting(null); setMessage(''); setError('')
    setDraft({ name: entry.name, capacity: String(entry.capacity ?? 30), roomType: entry.roomType ?? 'Лекционная', studentCount: String(entry.studentCount ?? 20), code: entry.code ?? '', equipmentIds: entry.equipmentIds, subjectIds: entry.subjectIds })
  }
  function toggle(field: 'equipmentIds' | 'subjectIds', id: number) {
    setDraft(value => ({ ...value, [field]: value[field].includes(id) ? value[field].filter(x => x !== id) : [...value[field], id] }))
  }
  return <section aria-labelledby="catalog-title" className="catalog">
    <h1 id="catalog-title">Справочники</h1>
    <p>Для управления данными войдите в учётную запись. Просмотр опубликованного расписания доступен без входа.</p>
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status" aria-live="polite">{message}</p>
    {!session ? <form onSubmit={signIn} className="card">
      <h2>Вход</h2>
      <label htmlFor="login">Логин</label><input id="login" autoComplete="username" value={login} onChange={e => setLogin(e.target.value)} required maxLength={100} disabled={busy} />
      <label htmlFor="password">Пароль</label><input id="password" type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required maxLength={256} disabled={busy} />
      <button type="submit" disabled={busy}>{busy ? 'Входим…' : 'Войти'}</button>
    </form> : <>
      <div className="toolbar"><p>{session.user.displayName} · {canEdit ? 'Редактирование доступно' : 'Только просмотр'}</p><button onClick={signOut} disabled={busy}>Выйти</button></div>
      <nav aria-label="Управление"><button aria-pressed={section === 'catalog'} onClick={() => setSection('catalog')}>Управление справочниками</button> <button aria-pressed={section === 'planning'} onClick={() => setSection('planning')}>Планирование</button></nav>
      <div hidden={section !== 'planning'}>{section === 'planning' && <PlanningPanel session={session} data={data} loadingCatalog={loading} />}</div>
      <div hidden={section !== 'catalog'}>
      <nav aria-label="Справочники" className="tabs">{kinds.map(k => <button key={k} aria-pressed={kind === k} disabled={busy} onClick={() => { setKind(k); reset(); setError(''); setMessage('') }}>{labels[k]}</button>)}</nav>
      <div className="toolbar"><h2>{labels[kind]}</h2><button onClick={reload} disabled={busy || loading}>Обновить справочники</button></div>
      <p role="status">{loading ? 'Загружаем справочники…' : ''}</p>
      {!loading && <ul className="catalog-list">{data[kind].map(entry => <li key={entry.id} className="card">
        <h3>{entry.name}</h3>
        {kind === 'rooms' && <><p>{entry.roomType} · мест: {entry.capacity}</p><p>Оборудование: {entry.equipmentIds.map(id => data.equipment.find(x => x.id === id)?.name ?? `№${id}`).join(', ') || 'Не указано'}</p></>}
        {kind === 'groups' && <p>Студентов: {entry.studentCount}</p>}
        {kind === 'subjects' && <p>Код: {entry.code}</p>}
        {kind === 'teachers' && <p>Дисциплины: {entry.subjectIds.map(id => data.subjects.find(x => x.id === id)?.name ?? `№${id}`).join(', ') || 'Не указаны'}</p>}
        {canEdit && <div className="actions"><button onClick={() => edit(entry)} disabled={busy}>Изменить <span className="sr-only">{entry.name}</span></button><button onClick={() => { setDeleting(entry); setError('') }} disabled={busy}>Удалить <span className="sr-only">{entry.name}</span></button></div>}
      </li>)}</ul>}
      {!loading && !data[kind].length && <p>В этом справочнике пока нет записей.</p>}
      {deleting && <div className="card" role="group" aria-label="Подтверждение удаления"><p>Удалить «{deleting.name}»?</p><button onClick={remove} disabled={busy}>Подтвердить удаление</button> <button onClick={() => setDeleting(null)} disabled={busy}>Отмена</button></div>}
      {canEdit && <form onSubmit={save} className="card">
        <h2>{editing === null ? 'Новая запись' : 'Изменение записи'}</h2>
        <fieldset disabled={busy || loading}>
          <label htmlFor="entry-name">{kind === 'teachers' ? 'ФИО преподавателя' : 'Название'}</label><input id="entry-name" value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} required maxLength={150} />
          {kind === 'rooms' && <>
            <label htmlFor="capacity">Вместимость</label><input id="capacity" type="number" min={1} max={10000} step={1} value={draft.capacity} onChange={e => setDraft({ ...draft, capacity: e.target.value })} required />
            <label htmlFor="room-type">Тип аудитории</label><select id="room-type" value={draft.roomType} onChange={e => setDraft({ ...draft, roomType: e.target.value })}><option>Лекционная</option><option>Компьютерная</option><option>Лаборатория</option></select>
            <fieldset><legend>Оборудование</legend>{data.equipment.map(entry => <label className="check" key={entry.id}><input type="checkbox" checked={draft.equipmentIds.includes(entry.id)} onChange={() => toggle('equipmentIds', entry.id)} />{entry.name}</label>)}{!data.equipment.length && <p>Сначала добавьте оборудование.</p>}</fieldset>
          </>}
          {kind === 'groups' && <><label htmlFor="student-count">Численность группы</label><input id="student-count" type="number" min={1} max={10000} step={1} value={draft.studentCount} onChange={e => setDraft({ ...draft, studentCount: e.target.value })} required /></>}
          {kind === 'subjects' && <><label htmlFor="subject-code">Код дисциплины</label><input id="subject-code" value={draft.code} onChange={e => setDraft({ ...draft, code: e.target.value })} required maxLength={50} /></>}
          {kind === 'teachers' && <fieldset><legend>Дисциплины преподавателя</legend>{data.subjects.map(entry => <label className="check" key={entry.id}><input type="checkbox" checked={draft.subjectIds.includes(entry.id)} onChange={() => toggle('subjectIds', entry.id)} />{entry.name}</label>)}{!data.subjects.length && <p>Сначала добавьте дисциплины.</p>}</fieldset>}
          <div className="actions"><button type="submit">{busy ? 'Сохраняем…' : 'Сохранить'}</button>{editing !== null && <button type="button" onClick={reset}>Отменить изменение</button>}</div>
        </fieldset>
      </form>}
      </div>
    </>}
  </section>
}
