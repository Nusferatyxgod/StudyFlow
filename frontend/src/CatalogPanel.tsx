import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, ApiError, errorMessage } from './api'
import PlanningPanel from './PlanningPanel'
import type { CalculationNavigation } from './WorkloadCalculationPanel'
import type { CatalogTarget } from './CalculationReadinessPanel'
import { lessonKindLabel } from './lessonKind'

type Kind = 'rooms' | 'groups' | 'teachers' | 'subjects' | 'equipment'
type Entry = { id: number; name: string; capacity: number | null; roomType: string | null; studentCount: number | null; code: string | null; equipmentIds: number[]; subjectIds: number[]; teacherIds?: number[]; equipmentKnown: boolean; characteristics?: { status: string; reason: string; fields: string[]; computerCount: number | null; profile: string | null; evidence?: { field: string; value: string; sourceUrl: string; checkedOn: string }[] | null; requirements: { kind: string; equipment: string[]; software: string | null }[] | null } | null }
export type Data = Record<Kind, Entry[]>
type User = { id: number; login: string; displayName: string; role: string; expiresAt: string }
export type Session = { token: string; user: User }
type Draft = { name: string; capacity: string; roomType: string; studentCount: string; code: string; equipmentIds: number[]; teacherIds: number[]; expectedTeacherIds: number[]; equipmentKnown: boolean }
const kinds: Kind[] = ['rooms', 'groups', 'teachers', 'subjects', 'equipment']
const labels: Record<Kind, string> = { rooms: 'Аудитории', groups: 'Группы', teachers: 'Преподаватели', subjects: 'Дисциплины', equipment: 'Оборудование' }
const emptyData: Data = { rooms: [], groups: [], teachers: [], subjects: [], equipment: [] }
function blank(): Draft { return { name: '', capacity: '', roomType: '', studentCount: '', code: '', equipmentIds: [], teacherIds: [], expectedTeacherIds: [], equipmentKnown: false } }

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
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [teacherSearch, setTeacherSearch] = useState('')
  const [teacherPage, setTeacherPage] = useState(1)
  const [catalogVisit, setCatalogVisit] = useState<{ entryIds?: number[] | null } | null>(null)
  const calculation = useRef<CalculationNavigation>(null)
  const catalogHeading = useRef<HTMLHeadingElement>(null)
  const editHeading = useRef<HTMLHeadingElement>(null)
  const returnButton = useRef<HTMLButtonElement>(null)
  const focusReturnAfterSave = useRef(false)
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
  useEffect(() => {
    if (busy || !focusReturnAfterSave.current) return
    focusReturnAfterSave.current = false
    returnButton.current?.focus()
  }, [busy])
  function reset() { setDraft(blank()); setEditing(null); setDeleting(null); setTeacherSearch(''); setTeacherPage(1) }
  function reload() { setLoading(true); setError(''); setRefresh(value => value + 1) }
  function selectKind(next: Kind) {
    setKind(next); reset(); setSearch(''); setPage(1); setError(''); setMessage('')
    setCatalogVisit(visit => visit ? {} : null)
  }
  function openCatalog(target: CatalogTarget) {
    if (!canEdit) return
    const ids = target.entryIds
    const entry = ids?.length === 1 ? data[target.kind].find(item => item.id === ids[0]) : undefined
    selectKind(target.kind)
    if (entry) edit(entry)
    setCatalogVisit({ entryIds: target.entryIds })
    setSection('catalog')
    requestAnimationFrame(() => (entry ? editHeading : catalogHeading).current?.focus())
  }
  function openPlanning() {
    setSection('planning')
    setCatalogVisit(null)
    if (catalogVisit) requestAnimationFrame(() => calculation.current?.focusReadiness())
  }
  function catalogChanged() {
    reload()
    if (!catalogVisit) return
    calculation.current?.refreshSources()
    focusReturnAfterSave.current = true
  }
  function failure(e: unknown) {
    setError(errorMessage(e))
    if (e instanceof ApiError && e.status === 401) { setSession(null); setData(emptyData); reset() }
  }
  async function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<Session>('/api/auth/login', { method: 'POST', body: JSON.stringify({ login, password }) })
      setPassword(''); setLoading(true); setSession(result); reset(); setSearch(''); setPage(1); setCatalogVisit(null)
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
      ...(kind === 'rooms' ? { capacity: draft.capacity === '' ? null : Number(draft.capacity), roomType: draft.roomType || null, equipmentIds: draft.equipmentIds, equipmentKnown: draft.equipmentKnown } : {}),
      ...(kind === 'groups' ? { studentCount: draft.studentCount === '' ? null : Number(draft.studentCount) } : {}),
      ...(kind === 'subjects' ? { code: draft.code || null, teacherIds: draft.teacherIds, ...(editing !== null ? { expectedTeacherIds: draft.expectedTeacherIds } : {}) } : {}),
    }
    try {
      await api(`/api/catalog/${kind}${editing === null ? '' : `/${editing}`}`, { method: editing === null ? 'POST' : 'PUT', body: JSON.stringify(input) }, session.token)
      setMessage(editing === null ? 'Запись добавлена.' : 'Изменения сохранены.')
      setSearch(catalogVisit?.entryIds ? '' : draft.name); setPage(1); reset(); catalogChanged()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  async function remove() {
    if (!session || !deleting) return
    setBusy(true); setError(''); setMessage('')
    try {
      await api(`/api/catalog/${kind}/${deleting.id}`, { method: 'DELETE' }, session.token)
      setMessage('Запись удалена.'); reset(); catalogChanged()
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  function edit(entry: Entry) {
    setEditing(entry.id); setDeleting(null); setMessage(''); setError('')
    setTeacherSearch(''); setTeacherPage(1)
    const teacherIds = entry.teacherIds ?? data.teachers.filter(teacher => teacher.subjectIds.includes(entry.id)).map(teacher => teacher.id)
    setDraft({ name: entry.name, capacity: entry.capacity === null ? '' : String(entry.capacity), roomType: entry.roomType ?? '', studentCount: entry.studentCount === null ? '' : String(entry.studentCount), code: entry.code ?? '', equipmentIds: entry.equipmentIds, teacherIds: [...teacherIds], expectedTeacherIds: [...teacherIds], equipmentKnown: entry.equipmentKnown })
  }
  function toggle(field: 'equipmentIds' | 'teacherIds', id: number) {
    setDraft(value => ({ ...value, [field]: value[field].includes(id) ? value[field].filter(x => x !== id) : [...value[field], id] }))
  }
  const targetIds = catalogVisit?.entryIds
  const scopedEntries = targetIds ? data[kind].filter(entry => targetIds.includes(entry.id)) : data[kind]
  const filtered = scopedEntries.filter(entry => `${entry.name} ${entry.code ?? ''}`.toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru')))
  const pages = Math.max(1, Math.ceil(filtered.length / 25))
  const visiblePage = Math.min(page, pages)
  const matchingTeachers = data.teachers.filter(teacher => teacher.name.toLocaleLowerCase('ru').includes(teacherSearch.toLocaleLowerCase('ru')))
  const teacherPages = Math.max(1, Math.ceil(matchingTeachers.length / 25))
  const visibleTeacherPage = Math.min(teacherPage, teacherPages)
  return <section aria-labelledby="catalog-title" className="catalog">
    <h1 id="catalog-title">{session ? 'Рабочее пространство' : 'Справочники'}</h1>
    <p>{session ? 'Управляйте данными и создавайте расписание в одном месте.' : 'Для управления данными войдите в учётную запись. Просмотр опубликованного расписания доступен без входа.'}</p>
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status" aria-live="polite">{message}</p>
    {!session ? <form onSubmit={signIn} className="card">
      <h2>Вход</h2>
      <label htmlFor="login">Логин</label><input id="login" autoComplete="username" value={login} onChange={e => setLogin(e.target.value)} required maxLength={100} disabled={busy} />
      <label htmlFor="password">Пароль</label><input id="password" type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required maxLength={256} disabled={busy} />
      <button type="submit" disabled={busy}>{busy ? 'Входим…' : 'Войти'}</button>
    </form> : <>
      <div className="toolbar"><p>{session.user.displayName} · {canEdit ? 'Редактирование доступно' : 'Только просмотр'}</p><button onClick={signOut} disabled={busy}>Выйти</button></div>
      <nav aria-label="Управление"><button aria-pressed={section === 'catalog'} onClick={() => setSection('catalog')}>Управление справочниками</button> <button aria-pressed={section === 'planning'} disabled={busy && !!catalogVisit} onClick={openPlanning}>Планирование</button></nav>
      <div hidden={section !== 'planning'}>{(section === 'planning' || catalogVisit) && <PlanningPanel session={session} data={data} loadingCatalog={loading}
        onCatalogApplied={reload} calculation={calculation} onOpenCatalog={openCatalog} />}</div>
      <div hidden={section !== 'catalog'}>
      {catalogVisit && <button type="button" ref={returnButton} disabled={busy} onClick={openPlanning}>Вернуться к проверке данных</button>}
      <nav aria-label="Справочники" className="tabs">{kinds.map(k => <button key={k} aria-pressed={kind === k} disabled={busy} onClick={() => selectKind(k)}>{labels[k]}</button>)}</nav>
      <div className="toolbar"><h2 ref={catalogHeading} tabIndex={-1}>{labels[kind]}</h2><button onClick={reload} disabled={busy || loading}>Обновить справочники</button></div>
      <p role="status">{loading ? 'Загружаем справочники…' : ''}</p>
      {catalogVisit?.entryIds && <div className="toolbar">
        <p>{!loading && !scopedEntries.length ? 'Записи из замечания недоступны. Обновите справочник или выберите другую запись.' : 'Показаны записи из замечания.'}</p>
        <button type="button" disabled={busy} onClick={() => { setCatalogVisit({}); setSearch(''); setPage(1) }}>Показать весь справочник</button>
      </div>}
      <label>Поиск в справочнике<input value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} /></label>
      {!loading && <ul className="catalog-list">{filtered.slice((visiblePage - 1) * 25, visiblePage * 25).map(entry => <li key={entry.id} className="card">
        <h3>{entry.name}</h3>
        {kind === 'rooms' && <><p>{entry.roomType ?? 'Тип неизвестен'} · мест: {entry.capacity ?? 'неизвестно'}</p><p>Оборудование: {entry.equipmentIds.map(id => data.equipment.find(x => x.id === id)?.name ?? 'Неизвестное оборудование').join(', ') || (entry.equipmentKnown ? 'Нет' : 'Неизвестно')}{!entry.equipmentKnown && !!entry.equipmentIds.length && ' · перечень неполный'}</p></>}
        {kind === 'groups' && <p>Студентов: {entry.studentCount ?? 'неизвестно'}</p>}
        {kind === 'subjects' && entry.code && <p>Код: {entry.code}</p>}
        {kind === 'subjects' && <p>Закреплённые преподаватели: {data.teachers.filter(teacher => (entry.teacherIds ?? []).includes(teacher.id)).map(teacher => teacher.name).join(', ') || 'Не назначены'}</p>}
        {kind === 'teachers' && <p>Дисциплины: {entry.subjectIds.map(id => data.subjects.find(x => x.id === id)?.name ?? `№${id}`).join(', ') || 'Не указаны'}</p>}
        {entry.characteristics && <>
          {entry.characteristics.status === 'test' && <small>Часть характеристик требует уточнения.</small>}
          {kind === 'rooms' && entry.characteristics.profile && entry.characteristics.profile !== entry.roomType && <p>Назначение: {entry.characteristics.profile}</p>}
          {kind === 'rooms' && entry.characteristics.computerCount != null && entry.characteristics.computerCount > 0 && <p>Компьютеров: {entry.characteristics.computerCount}</p>}
          {!!entry.characteristics.requirements?.length && <details><summary>Оборудование для занятий</summary>{entry.characteristics.requirements.map(r => <p key={r.kind}>{lessonKindLabel(r.kind)}: {r.equipment.join(', ') || 'Без специального оборудования'}{r.software ? ` · ${r.software}` : ''}</p>)}</details>}
          {!!entry.characteristics.evidence?.length && <details><summary>Сведения ДГТУ</summary>{entry.characteristics.evidence.map((e, i) => <p key={i}>{e.value} · <a href={e.sourceUrl} target="_blank" rel="noreferrer">Источник</a></p>)}</details>}
        </>}
        {canEdit && <div className="actions"><button onClick={() => edit(entry)} disabled={busy}>Изменить <span className="sr-only">{entry.name}</span></button><button onClick={() => { setDeleting(entry); setError('') }} disabled={busy}>Удалить <span className="sr-only">{entry.name}</span></button></div>}
      </li>)}</ul>}
      {!loading && !data[kind].length && <p>В этом справочнике пока нет записей.</p>}
      {!loading && <><p>Найдено: {filtered.length} из {data[kind].length} · страница {visiblePage} из {pages}.</p><button disabled={busy || visiblePage <= 1} onClick={() => setPage(visiblePage - 1)}>Предыдущие записи справочника</button> <button disabled={busy || visiblePage >= pages} onClick={() => setPage(visiblePage + 1)}>Следующие записи справочника</button></>}
      {deleting && <div className="card" role="group" aria-label="Подтверждение удаления"><p>Удалить «{deleting.name}»?</p>{kind === 'teachers' && <p>Закрепления этого преподавателя будут сняты. Дисциплины сохранятся; опубликованное расписание обновляется отдельной публикацией.</p>}<button onClick={remove} disabled={busy}>Подтвердить удаление</button> <button onClick={() => setDeleting(null)} disabled={busy}>Отмена</button></div>}
      {canEdit && <form onSubmit={save} className="card">
        <h2 ref={editHeading} tabIndex={-1}>{editing === null ? 'Новая запись' : 'Изменение записи'}</h2>
        <fieldset disabled={busy || loading}>
          <label htmlFor="entry-name">{kind === 'teachers' ? 'ФИО преподавателя' : 'Название'}</label><input id="entry-name" value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} required maxLength={150} />
          {kind === 'rooms' && <>
            <label htmlFor="capacity">Вместимость (пусто — неизвестна)</label><input id="capacity" type="number" min={1} max={10000} step={1} value={draft.capacity} onChange={e => setDraft({ ...draft, capacity: e.target.value })} />
            <label htmlFor="room-type">Тип аудитории</label><select id="room-type" value={draft.roomType} onChange={e => setDraft({ ...draft, roomType: e.target.value })}><option value="">Неизвестен</option><option>Лекционная</option><option>Компьютерная</option><option>Лаборатория</option></select>
            <label><input type="checkbox" checked={draft.equipmentKnown} onChange={e => setDraft({ ...draft, equipmentKnown: e.target.checked })} />Оснащение аудитории проверено</label>
            <fieldset><legend>Оборудование</legend>{data.equipment.map(entry => <label className="check" key={entry.id}><input type="checkbox" checked={draft.equipmentIds.includes(entry.id)} onChange={() => toggle('equipmentIds', entry.id)} />{entry.name}</label>)}{!data.equipment.length && <p>Сначала добавьте оборудование.</p>}</fieldset>
          </>}
          {kind === 'groups' && <><label htmlFor="student-count">Численность группы (пусто — неизвестна)</label><input id="student-count" type="number" min={1} max={10000} step={1} value={draft.studentCount} onChange={e => setDraft({ ...draft, studentCount: e.target.value })} /></>}
          {kind === 'subjects' && <><label htmlFor="subject-code">Код дисциплины (пусто — неизвестен)</label><input id="subject-code" value={draft.code} onChange={e => setDraft({ ...draft, code: e.target.value })} maxLength={50} /></>}
          {kind === 'subjects' && <fieldset>
            <legend>Закреплённые преподаватели</legend>
            <p>Выберите преподавателей, которые могут вести эту дисциплину. Можно сохранить дисциплину без преподавателей.</p>
            <p role="status">Выбрано преподавателей: {draft.teacherIds.length}</p>
            {!!draft.teacherIds.length && <details><summary>Посмотреть выбранных преподавателей</summary>{data.teachers.filter(teacher => draft.teacherIds.includes(teacher.id)).map(teacher => <p key={teacher.id}>{teacher.name} <button type="button" onClick={() => toggle('teacherIds', teacher.id)}>Снять закрепление <span className="sr-only">{teacher.name}</span></button></p>)}</details>}
            <label htmlFor="teacher-search">Поиск преподавателя</label><input id="teacher-search" value={teacherSearch} onChange={e => { setTeacherSearch(e.target.value); setTeacherPage(1) }} />
            {matchingTeachers.slice((visibleTeacherPage - 1) * 25, visibleTeacherPage * 25).map(teacher => <label className="check" key={teacher.id}><input type="checkbox" checked={draft.teacherIds.includes(teacher.id)} onChange={() => toggle('teacherIds', teacher.id)} />{teacher.name}</label>)}
            {!data.teachers.length ? <p>Преподавателей пока нет. Их можно добавить и закрепить позже.</p> : !matchingTeachers.length && <p>Преподаватели не найдены.</p>}
            {teacherPages > 1 && <div className="actions"><span>Страница преподавателей {visibleTeacherPage} из {teacherPages}</span><button type="button" disabled={visibleTeacherPage <= 1} onClick={() => setTeacherPage(visibleTeacherPage - 1)}>Предыдущие преподаватели</button><button type="button" disabled={visibleTeacherPage >= teacherPages} onClick={() => setTeacherPage(visibleTeacherPage + 1)}>Следующие преподаватели</button></div>}
          </fieldset>}
          {kind === 'teachers' && <p>Закрепление преподавателей выполняется в разделе «Дисциплины». Изменение ФИО сохраняет действующие закрепления.</p>}
          <div className="actions"><button type="submit">{busy ? 'Сохраняем…' : 'Сохранить'}</button>{editing !== null && <button type="button" onClick={reset}>Отменить изменение</button>}</div>
        </fieldset>
      </form>}
      </div>
    </>}
  </section>
}

