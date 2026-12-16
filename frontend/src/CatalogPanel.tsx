import TeacherAdmin from './TeacherAdmin'
import { lazy, Suspense, useEffect, useRef, useState } from 'react'
import type { FormEvent, ReactNode } from 'react'
import { api, ApiError, errorMessage } from './api'
import { lessonKindLabel } from './lessonKind'

type Kind = 'rooms' | 'groups' | 'teachers' | 'subjects' | 'equipment'
import StudentProfile from './StudentProfile'
import TeacherHomework from './TeacherHomework'
import './CatalogEditor.css'

const PlanningPanel = lazy(() => import('./PlanningPanel'))

type Entry = { id: number; name: string; capacity: number | null; roomType: string | null; studentCount: number | null; code: string | null; equipmentIds: number[]; subjectIds: number[]; teacherIds?: number[]; equipmentKnown: boolean; characteristics?: { status: string; reason: string; fields: string[]; computerCount: number | null; profile: string | null; evidence?: { field: string; value: string; sourceUrl: string; checkedOn: string }[] | null; requirements: { kind: string; equipment: string[]; software: string | null }[] | null } | null }
export type Data = Record<Kind, Entry[]>
type User = { id: number; login: string; displayName: string; role: string; expiresAt: string }
export type Session = { token: string; user: User }
type Draft = { name: string; capacity: string; roomType: string; studentCount: string; code: string; equipmentIds: number[]; teacherIds: number[]; expectedTeacherIds: number[]; equipmentKnown: boolean }
const kinds: Kind[] = ['rooms', 'groups', 'teachers', 'subjects', 'equipment']
const labels: Record<Kind, string> = { rooms: 'Аудитории', groups: 'Группы', teachers: 'Преподаватели', subjects: 'Дисциплины', equipment: 'Оборудование' }
const emptyData: Data = { rooms: [], groups: [], teachers: [], subjects: [], equipment: [] }
function blank(): Draft { return { name: '', capacity: '', roomType: '', studentCount: '', code: '', equipmentIds: [], teacherIds: [], expectedTeacherIds: [], equipmentKnown: false } }

export default function CatalogPanel({ active, section, session, restored, sessionError, setSession, onStudentGroup, studentSchedule, scheduleRefresh }: {
  active: boolean; section: 'catalog' | 'planning' | 'student' | 'admin'; session: Session | null; restored: boolean; sessionError: string
  setSession: (session: Session | null) => void; onStudentGroup: (group: string | null) => void; studentSchedule: ReactNode; scheduleRefresh: number
}) {
  const student = session?.user.role === 'student'
  const teacher = session?.user.role === 'teacher'
  const [register, setRegister] = useState(false)
  const [displayName, setDisplayName] = useState('')
  const [confirmation, setConfirmation] = useState('')
  const [login, setLogin] = useState('')
  const [password, setPassword] = useState('')
  const [rememberMe, setRememberMe] = useState(false)
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [data, setData] = useState<Data>(emptyData)
  const [kind, setKind] = useState<Kind>('rooms')
  const [draft, setDraft] = useState<Draft>(blank)
  const [editing, setEditing] = useState<number | null>(null)
  const editor = useRef<HTMLDialogElement>(null)
  const inlineForm = useRef<HTMLFormElement>(null)
  const [inlineSize, setInlineSize] = useState(0)
  const editorTrigger = useRef<HTMLButtonElement | null>(null)
  const [deleting, setDeleting] = useState<Entry | null>(null)
  const [refresh, setRefresh] = useState(0)
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [teacherSearch, setTeacherSearch] = useState('')
  const [teacherPage, setTeacherPage] = useState(1)
  const canEdit = session?.user.role === 'dispatcher' || session?.user.role === 'admin'
  useEffect(() => {
    if (!session || !active || !canEdit || section === 'student' || section === 'admin') return
    const controller = new AbortController()
    Promise.all(kinds.map(async k => [k, await api<Entry[]>(`/api/catalog/${k}`, { signal: controller.signal }, session.token)] as const))
      .then(entries => { setData(Object.fromEntries(entries) as Data); setLoading(false) })
      .catch(e => {
        if (controller.signal.aborted) return
        setLoading(false); setError(errorMessage(e))
        if (e instanceof ApiError && e.status === 401) { setSession(null); setData(emptyData) }
      })
    return () => controller.abort()
  }, [session, active, refresh, section, canEdit, setSession])
  const showEditor = editing !== null && kind === 'subjects' && canEdit && active && section === 'catalog'
  useEffect(() => {
    if (!showEditor) return
    const dialog = editor.current
    if (dialog && !dialog.open) {
      dialog.showModal()
      dialog.querySelector<HTMLInputElement>('#drawer-entry-name')?.focus({ preventScroll: true })
    }
    return () => { if (dialog?.open) dialog.close() }
  }, [showEditor])
  function reset() { setDraft(blank()); setEditing(null); setDeleting(null); setTeacherSearch(''); setTeacherPage(1) }
  function closeEditor() {
    editor.current?.close()
    editorTrigger.current?.focus({ preventScroll: true })
    editorTrigger.current = null
    reset()
    setError('')
  }
  function reload() { setLoading(true); setError(''); setRefresh(value => value + 1) }
  function failure(e: unknown) {
    setError(errorMessage(e))
    if (e instanceof ApiError && e.status === 401) { setSession(null); setData(emptyData); reset() }
  }
  async function signIn(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<Session>('/api/auth/login', { method: 'POST', body: JSON.stringify({ login, password, rememberMe }) })
      setPassword(''); setLoading(true); setSession(result); reset(); setSearch(''); setPage(1)
    } catch (e) { failure(e) }
    finally { setBusy(false) }
  }
  function switchAuthMode(next: boolean) {
    setRegister(next); setPassword(''); setConfirmation(''); setDisplayName(''); setError(''); setMessage('')
  }
  async function registerStudent(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setError(''); setMessage('')
    if (password !== confirmation) { setError('Пароли не совпадают.'); return }
    setBusy(true)
    try {
      const response = await fetch('/api/auth/register', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ login: login.trim(), displayName: displayName.trim(), password }) })
      if (!response.ok) {
        const body = await response.json().catch(() => ({})) as { message?: string }
        throw new ApiError(response.status, body.message ?? (response.status === 429 ? 'Слишком много попыток регистрации. Подождите минуту.' : 'Не удалось создать учётную запись. Попробуйте ещё раз.'))
      }
      switchAuthMode(false); setMessage('Учётная запись создана. Войдите с новым паролем.')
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
      if (showEditor) { closeEditor(); setRefresh(value => value + 1) }
      else { setSearch(draft.name); setPage(1); reset(); reload() }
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
  function edit(entry: Entry, trigger: HTMLButtonElement) {
    editorTrigger.current = trigger
    setInlineSize(inlineForm.current?.getBoundingClientRect().height ?? 0)
    setEditing(entry.id); setDeleting(null); setMessage(''); setError('')
    setTeacherSearch(''); setTeacherPage(1)
    const teacherIds = entry.teacherIds ?? data.teachers.filter(teacher => teacher.subjectIds.includes(entry.id)).map(teacher => teacher.id)
    setDraft({ name: entry.name, capacity: entry.capacity === null ? '' : String(entry.capacity), roomType: entry.roomType ?? '', studentCount: entry.studentCount === null ? '' : String(entry.studentCount), code: entry.code ?? '', equipmentIds: entry.equipmentIds, teacherIds: [...teacherIds], expectedTeacherIds: [...teacherIds], equipmentKnown: entry.equipmentKnown })
  }
  function toggle(field: 'equipmentIds' | 'teacherIds', id: number) {
    setDraft(value => ({ ...value, [field]: value[field].includes(id) ? value[field].filter(x => x !== id) : [...value[field], id] }))
  }
  const filtered = data[kind].filter(entry => `${entry.name} ${entry.code ?? ''}`.toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru')))
  const pages = Math.max(1, Math.ceil(filtered.length / 25))
  const visiblePage = Math.min(page, pages)
  const matchingTeachers = data.teachers.filter(teacher => teacher.name.toLocaleLowerCase('ru').includes(teacherSearch.toLocaleLowerCase('ru')))
  const teacherPages = Math.max(1, Math.ceil(matchingTeachers.length / 25))
  const visibleTeacherPage = Math.min(teacherPage, teacherPages)
  const editorFields = (prefix = '') => (
          <fieldset disabled={busy || loading}>
          <label htmlFor={prefix + 'entry-name'}>{kind === 'teachers' ? 'ФИО преподавателя' : 'Название'}</label><input id={prefix + 'entry-name'} value={draft.name} onChange={e => setDraft({ ...draft, name: e.target.value })} required maxLength={150} />
          {kind === 'rooms' && <>
            <label htmlFor={prefix + 'capacity'}>Вместимость (пусто — неизвестна)</label><input id={prefix + 'capacity'} type="number" min={1} max={10000} step={1} value={draft.capacity} onChange={e => setDraft({ ...draft, capacity: e.target.value })} />
            <label htmlFor={prefix + 'room-type'}>Тип аудитории</label><select id={prefix + 'room-type'} value={draft.roomType} onChange={e => setDraft({ ...draft, roomType: e.target.value })}><option value="">Неизвестен</option><option>Лекционная</option><option>Компьютерная</option><option>Лаборатория</option><option>Практическая</option><option>Смешанная</option><option>Спортивная</option><option>Универсальная</option></select>
            <label><input type="checkbox" checked={draft.equipmentKnown} onChange={e => setDraft({ ...draft, equipmentKnown: e.target.checked })} />Учитывать выбранное оснащение при расчёте</label>
            <fieldset><legend>Оборудование</legend>{data.equipment.map(entry => <label className="check" key={entry.id}><input type="checkbox" checked={draft.equipmentIds.includes(entry.id)} onChange={() => toggle('equipmentIds', entry.id)} />{entry.name}</label>)}{!data.equipment.length && <p>Сначала добавьте оборудование.</p>}</fieldset>
          </>}
          {kind === 'groups' && <><label htmlFor={prefix + 'student-count'}>Численность группы (пусто — неизвестна)</label><input id={prefix + 'student-count'} type="number" min={1} max={10000} step={1} value={draft.studentCount} onChange={e => setDraft({ ...draft, studentCount: e.target.value })} /></>}
          {kind === 'subjects' && <><label htmlFor={prefix + 'subject-code'}>Код дисциплины (пусто — неизвестен)</label><input id={prefix + 'subject-code'} value={draft.code} onChange={e => setDraft({ ...draft, code: e.target.value })} maxLength={50} /></>}
          {kind === 'subjects' && <fieldset>
            <legend>Закреплённые преподаватели</legend>
            <p>Выберите преподавателей, которые могут вести эту дисциплину. Можно сохранить дисциплину без преподавателей.</p>
            <p role="status">Выбрано преподавателей: {draft.teacherIds.length}</p>
            {!!draft.teacherIds.length && <details><summary>Посмотреть выбранных преподавателей</summary>{data.teachers.filter(teacher => draft.teacherIds.includes(teacher.id)).map(teacher => <p key={teacher.id}>{teacher.name} <button type="button" onClick={() => toggle('teacherIds', teacher.id)}>Снять закрепление <span className="sr-only">{teacher.name}</span></button></p>)}</details>}
            <label htmlFor={prefix + 'teacher-search'}>Поиск преподавателя</label><input id={prefix + 'teacher-search'} value={teacherSearch} onChange={e => { setTeacherSearch(e.target.value); setTeacherPage(1) }} />
            {matchingTeachers.slice((visibleTeacherPage - 1) * 25, visibleTeacherPage * 25).map(teacher => <label className="check" key={teacher.id}><input type="checkbox" checked={draft.teacherIds.includes(teacher.id)} onChange={() => toggle('teacherIds', teacher.id)} />{teacher.name}</label>)}
            {!data.teachers.length ? <p>Преподавателей пока нет. Их можно добавить и закрепить позже.</p> : !matchingTeachers.length && <p>Преподаватели не найдены.</p>}
            {teacherPages > 1 && <div className="actions"><span>Страница преподавателей {visibleTeacherPage} из {teacherPages}</span><button type="button" disabled={visibleTeacherPage <= 1} onClick={() => setTeacherPage(visibleTeacherPage - 1)}>Предыдущие преподаватели</button><button type="button" disabled={visibleTeacherPage >= teacherPages} onClick={() => setTeacherPage(visibleTeacherPage + 1)}>Следующие преподаватели</button></div>}
          </fieldset>}
          {kind === 'teachers' && <p>Закрепление преподавателей выполняется в разделе «Дисциплины». Изменение ФИО сохраняет действующие закрепления.</p>}
          </fieldset>
  )
  return <section aria-labelledby="catalog-title" className="catalog">
    <h1 id="catalog-title">{section === 'admin' && session?.user.role === 'admin' ? 'Управление преподавателями' : teacher ? 'Кабинет преподавателя' : student ? 'Кабинет студента' : canEdit ? (section === 'planning' ? 'Составитель расписания' : 'Справочники') : 'Вход в StudyFlow'}</h1>
    {section !== 'admin' && !student && <p>{teacher ? 'Выдавайте ДЗ своим группам и проверяйте нагрузку перед публикацией.' : canEdit ? (section === 'planning' ? 'Готовьте черновик и публикуйте расписание.' : 'Управляйте аудиториями, группами и другими данными для составителя.') : 'Войдите в свой кабинет. Опубликованное расписание доступно без входа.'}</p>}
    {(!showEditor && (error || sessionError)) && <p role="alert" className="error">{error || sessionError}</p>}
    <p role="status" aria-live="polite">{message}</p>
    {!restored ? <p role="status">Проверяем вход…</p> : !session ? register && section !== 'admin' ? <form onSubmit={registerStudent} className="card">
      <h2>Регистрация студента</h2>
      <p>Это отдельная учётная запись StudyFlow. Пароль от ДГТУ не нужен.</p>
      <label htmlFor="student-name">ФИО</label><input id="student-name" autoComplete="name" aria-describedby="student-name-help" value={displayName} onChange={e => setDisplayName(e.target.value)} required maxLength={80} disabled={busy} />
      <small id="student-name-help">Укажите фамилию, имя и отчество, если оно есть.</small>
      <label htmlFor="register-login">Электронная почта</label><input id="register-login" inputMode="email" autoComplete="email" autoCapitalize="none" spellCheck={false} aria-describedby="register-login-help" value={login} onChange={e => setLogin(e.target.value)} required maxLength={254} disabled={busy} />
      <small id="register-login-help">Подойдёт любой домен. Этот адрес будет вашим логином.</small>
      <label htmlFor="register-password">Пароль</label><input id="register-password" type="password" autoComplete="new-password" value={password} onChange={e => setPassword(e.target.value)} required minLength={12} maxLength={256} disabled={busy} />
      <label htmlFor="register-confirmation">Повторите пароль</label><input id="register-confirmation" type="password" autoComplete="new-password" value={confirmation} onChange={e => setConfirmation(e.target.value)} required minLength={12} maxLength={256} disabled={busy} />
      <button type="submit" disabled={busy}>{busy ? 'Создаём…' : 'Создать аккаунт'}</button>
      <button type="button" disabled={busy} onClick={() => switchAuthMode(false)}>Назад ко входу</button>
    </form> : <form onSubmit={signIn} className="card">
      <h2>Вход</h2>
      <label htmlFor="login">Логин</label><input id="login" autoComplete="username" autoCapitalize="none" spellCheck={false} aria-describedby="login-help" value={login} onChange={e => setLogin(e.target.value)} required maxLength={254} disabled={busy} />
      <small id="login-help">Если регистрировались по почте, введите её. Старые логины тоже работают.</small>
      <label htmlFor="password">Пароль</label><input id="password" type="password" autoComplete="current-password" value={password} onChange={e => setPassword(e.target.value)} required maxLength={256} disabled={busy} />
      <label className="check"><input type="checkbox" checked={rememberMe} onChange={event => setRememberMe(event.target.checked)} disabled={busy} />Запомнить меня на 30 дней</label>
      <button type="submit" disabled={busy}>{busy ? 'Входим…' : 'Войти'}</button>
      {section !== 'admin' && <button type="button" disabled={busy} onClick={() => switchAuthMode(true)}>Регистрация студента</button>}
    </form> : <>
      <div className="toolbar"><p>{session.user.displayName} · {teacher ? 'Преподаватель' : session.user.role === 'admin' ? 'Администратор' : canEdit ? 'Диспетчер' : 'Студент'}</p><button onClick={signOut} disabled={busy}>Выйти</button></div>
      {student && active && <StudentProfile key={session.user.id} displayName={session.user.displayName} token={session.token} onStudentGroup={onStudentGroup} schedule={studentSchedule} scheduleRefresh={scheduleRefresh} />}
      {teacher && active && <TeacherHomework key={session.user.id} token={session.token} />}
      {session.user.role === 'admin' && active && section === 'admin' && <TeacherAdmin token={session.token} />}
      {canEdit && active && section === 'planning' && <Suspense fallback={<p role="status">Загружаем составитель…</p>}>
        <PlanningPanel session={session} data={data} loadingCatalog={loading} onCatalogApplied={reload} />
      </Suspense>}
      {canEdit && active && section === 'catalog' && <div>
      <nav aria-label="Справочники" className="tabs">{kinds.map(k => <button key={k} aria-pressed={kind === k} disabled={busy} onClick={() => { setKind(k); reset(); setSearch(''); setPage(1); setError(''); setMessage('') }}>{labels[k]}</button>)}</nav>
      <div className="toolbar"><h2>{labels[kind]}</h2><button onClick={reload} disabled={busy || loading}>Обновить справочники</button></div>
      <p role="status">{loading ? 'Загружаем справочники…' : ''}</p>
      <label>Поиск в справочнике<input value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} /></label>
      {!loading && <ul className="catalog-list">{filtered.slice((visiblePage - 1) * 25, visiblePage * 25).map(entry => <li key={entry.id} className="card">
        <h3>{entry.name}</h3>
        {kind === 'rooms' && <><p>{entry.roomType ?? 'Тип неизвестен'} · мест: {entry.capacity ?? 'неизвестно'}</p><p>Оборудование: {entry.equipmentIds.map(id => { const name = data.equipment.find(x => x.id === id)?.name; return name?.toLocaleLowerCase('ru') === 'пк' ? 'ПК' : name ?? 'Неизвестное оборудование' }).join(', ') || (entry.equipmentKnown ? 'Нет' : 'Неизвестно')}{!entry.equipmentKnown && !!entry.equipmentIds.length && ' · перечень неполный'}</p></>}
        {kind === 'groups' && <p>Студентов: {entry.studentCount ?? 'неизвестно'}</p>}
        {kind === 'subjects' && entry.code && <p>Код: {entry.code}</p>}
        {kind === 'subjects' && <p>Закреплённые преподаватели: {data.teachers.filter(teacher => (entry.teacherIds ?? []).includes(teacher.id)).map(teacher => teacher.name).join(', ') || 'Не назначены'}</p>}
        {kind === 'teachers' && <p>Дисциплины: {entry.subjectIds.map(id => data.subjects.find(x => x.id === id)?.name ?? `№${id}`).join(', ') || 'Не указаны'}</p>}
        {entry.characteristics && <>
          {entry.characteristics.status === 'test' && <small>Часть характеристик требует уточнения.</small>}
          {kind === 'rooms' && entry.characteristics.profile && !entry.roomType && <p>Назначение: {entry.characteristics.profile}</p>}
          {kind === 'rooms' && entry.characteristics.computerCount != null && entry.characteristics.computerCount > 0 && <p>Компьютеров: {entry.characteristics.computerCount}</p>}
          {!!entry.characteristics.requirements?.length && <details><summary>Оборудование для занятий</summary>{entry.characteristics.requirements.map(r => <p key={r.kind}>{lessonKindLabel(r.kind)}: {r.equipment.join(', ') || 'Без специального оборудования'}{r.software ? ` · ${r.software}` : ''}</p>)}</details>}
          {!(kind === 'rooms' && entry.characteristics.profile === 'ПК') && !!entry.characteristics.evidence?.length && <details><summary>Сведения ДГТУ</summary>{entry.characteristics.evidence.map((e, i) => <p key={i}>{e.value} · <a href={e.sourceUrl} target="_blank" rel="noreferrer">Источник</a></p>)}</details>}
        </>}
        {canEdit && <div className="actions"><button onClick={event => edit(entry, event.currentTarget)} disabled={busy}>Изменить <span className="sr-only">{entry.name}</span></button><button onClick={() => { setDeleting(entry); setError('') }} disabled={busy}>Удалить <span className="sr-only">{entry.name}</span></button></div>}
      </li>)}</ul>}
      {!loading && !data[kind].length && <p>В этом справочнике пока нет записей.</p>}
      {!loading && <><p>Найдено: {filtered.length} из {data[kind].length} · страница {visiblePage} из {pages}.</p><button disabled={busy || visiblePage <= 1} onClick={() => setPage(visiblePage - 1)}>Предыдущие записи справочника</button> <button disabled={busy || visiblePage >= pages} onClick={() => setPage(visiblePage + 1)}>Следующие записи справочника</button></>}
      {deleting && <div className="card" role="group" aria-label="Подтверждение удаления"><p>Удалить «{deleting.name}»?</p>{kind === 'teachers' && <p>Закрепления этого преподавателя будут сняты. Дисциплины сохранятся; опубликованное расписание обновляется отдельной публикацией.</p>}<button onClick={remove} disabled={busy}>Подтвердить удаление</button> <button onClick={() => setDeleting(null)} disabled={busy}>Отмена</button></div>}
      {showEditor && <dialog ref={editor} className="catalog-editor" aria-labelledby="catalog-editor-title"
        onCancel={event => { event.preventDefault(); if (!busy) closeEditor() }}>
        <form onSubmit={save} className="catalog-editor__form">
          <header className="catalog-editor__head">
            <div><small>{labels[kind]}</small><h2 id="catalog-editor-title">{editing === null ? 'Новая запись' : 'Изменение записи'}</h2></div>
            <button type="button" aria-label="Закрыть редактор" disabled={busy} onClick={closeEditor}>×</button>
          </header>
          <div className="catalog-editor__body">
          {error && <p role="alert" className="error">{error}</p>}
          {editorFields('drawer-')}
          </div>
          <footer className="catalog-editor__foot actions">
            <button type="button" disabled={busy} onClick={closeEditor}>Отмена</button>
            <button type="submit" disabled={busy || loading}>{busy ? 'Сохраняем…' : 'Сохранить'}</button>
          </footer>
        </form>
      </dialog>}
      {showEditor ? <div className="card" aria-hidden="true" style={{ height: inlineSize, visibility: 'hidden' }} /> :
      <form ref={inlineForm} onSubmit={save} className="card">
        <h2>{editing === null ? 'Новая запись' : 'Изменение записи'}</h2>
        {editorFields()}
        <div className="actions">
          <button type="submit" disabled={busy || loading}>{busy ? 'Сохраняем…' : 'Сохранить'}</button>
          {editing !== null && <button type="button" disabled={busy} onClick={reset}>Отменить изменение</button>}
        </div>
      </form>}
      </div>}
    </>}
  </section>
}

