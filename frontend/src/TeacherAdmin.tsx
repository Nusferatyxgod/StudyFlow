import { useEffect, useState, type FormEvent } from 'react'
import { api, errorMessage } from './api'
import './TeacherAdmin.css'

type Scope = { group: string; subject: string }
type Teacher = { id: number; login: string; displayName: string; scopes: Scope[] }
type Draft = { login: string; displayName: string; password: string; scopes: Scope[] }
const endpoint = '/api/auth/admin/teachers'
const blank = (): Draft => ({ login: '', displayName: '', password: '', scopes: [] })

export default function TeacherAdmin({ token }: { token: string }) {
  const [teachers, setTeachers] = useState<Teacher[]>([])
  const [draft, setDraft] = useState<Draft>(blank)
  const [editing, setEditing] = useState<Teacher | null>(null)
  const [groups, setGroups] = useState<string[]>([])
  const [subjects, setSubjects] = useState<string[]>([])
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [retry, setRetry] = useState(0)
  const [error, setError] = useState('')
  const [notice, setNotice] = useState('')
  useEffect(() => {
    const controller = new AbortController()
    const options = { signal: controller.signal, cache: 'no-store' as const }
    api<Teacher[]>(endpoint, options, token).then(rows => {
      if (!controller.signal.aborted) setTeachers(rows)
    }).catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    for (const [kind, setter] of [['groups', setGroups], ['subjects', setSubjects]] as const) {
      api<{ name: string }[]>('/api/catalog/' + kind, options, token).then(rows => {
        if (!controller.signal.aborted) setter(rows.map(x => x.name))
      }).catch(() => { /* The administrator can enter a name when the catalog is unavailable. */ })
    }
    return () => controller.abort()
  }, [retry, token])

  const reset = () => { setEditing(null); setDraft(blank()); setError(''); setNotice('') }
  function edit(teacher: Teacher) {
    setEditing(teacher); setDraft({ ...teacher, password: '' }); setError(''); setNotice('')
    requestAnimationFrame(() => document.getElementById('teacher-admin-editor')?.focus())
  }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy) return
    setBusy(true); setError(''); setNotice('')
    try {
      if (editing) {
        const scopes = draft.scopes.map(item => ({ group: item.group.trim(), subject: item.subject.trim() }))
        await api(endpoint + '/' + editing.id + '/scopes', { method: 'PUT', body: JSON.stringify({ scopes }) }, token)
        setTeachers(rows => rows.map(row => row.id === editing.id ? { ...row, scopes } : row))
        reset(); setNotice('Назначения обновлены.')
      } else {
        const saved = await api<Teacher>(endpoint, { method: 'POST', body: JSON.stringify(draft) }, token)
        setTeachers(rows => [...rows, saved].sort((a,b) => a.login.localeCompare(b.login)))
        reset(); setNotice('Преподаватель создан. Передайте ему логин и пароль лично.')
      }
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  const setScope = (index: number, field: keyof Scope, value: string) => setDraft(current => ({
    ...current, scopes: current.scopes.map((row, i) => i === index ? { ...row, [field]: value } : row),
  }))

  return <div className="teacher-admin">
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status">{notice}</p>
    <div className="teacher-admin__layout">
      <form className="card teacher-admin__card" onSubmit={save} aria-labelledby="teacher-admin-editor">
        <h2 id="teacher-admin-editor" tabIndex={-1}>{editing ? 'Назначения: ' + editing.displayName : 'Новый преподаватель'}</h2>
        <fieldset disabled={busy || loading}>
          {!editing && <>
            <label>Имя преподавателя<input required maxLength={80} value={draft.displayName} onChange={e => setDraft({ ...draft, displayName: e.target.value })} /></label>
            <label>Логин преподавателя<input required minLength={3} maxLength={32} pattern="[a-zA-Z0-9][a-zA-Z0-9_.\x2D]{2,31}" autoComplete="off" value={draft.login} onChange={e => setDraft({ ...draft, login: e.target.value })} /></label>
            <label>Пароль преподавателя<input type="password" required minLength={12} maxLength={256} autoComplete="new-password" value={draft.password} onChange={e => setDraft({ ...draft, password: e.target.value })} /></label>
          </>}
          <fieldset>
            <legend>Группы и предметы</legend>
            <p>Преподаватель сможет выдавать ДЗ только указанным группам по указанным предметам.</p>
            <datalist id="teacher-admin-groups">{groups.map(name => <option key={name} value={name} />)}</datalist>
            <datalist id="teacher-admin-subjects">{subjects.map(name => <option key={name} value={name} />)}</datalist>
            {draft.scopes.map((row, i) => <div className="teacher-admin__scope" key={i}>
              <label>Группа {i + 1}<input required maxLength={150} list="teacher-admin-groups" value={row.group} onChange={e => setScope(i, 'group', e.target.value)} /></label>
              <label>Предмет {i + 1}<input required maxLength={80} list="teacher-admin-subjects" value={row.subject} onChange={e => setScope(i, 'subject', e.target.value)} /></label>
              <button type="button" aria-label={'Убрать назначение ' + (i + 1)} onClick={() => setDraft({ ...draft, scopes: draft.scopes.filter((_, n) => n !== i) })}>Убрать</button>
            </div>)}
            <button type="button" disabled={draft.scopes.length >= 100} onClick={() => setDraft({ ...draft, scopes: [...draft.scopes, { group: '', subject: '' }] })}>+ Группа и предмет</button>
            {!draft.scopes.length && <p>Без назначений аккаунт сможет войти, но не сможет выдавать ДЗ.</p>}
          </fieldset>
          <div className="teacher-admin__actions">
            <button type="submit">{editing ? 'Сохранить назначения' : 'Создать преподавателя'}</button>
            {editing && <button type="button" onClick={reset}>Отмена</button>}
          </div>
        </fieldset>
      </form>
      <section className="card teacher-admin__card" aria-labelledby="teacher-admin-list">
        <h2 id="teacher-admin-list">Преподаватели</h2>
        <button type="button" disabled={loading || busy} onClick={() => { setLoading(true); setError(''); setRetry(i => i + 1) }}>Обновить список</button>
        {loading ? <p>Загружаем преподавателей…</p> : !teachers.length ? <p>Преподавателей пока нет.</p> :
          <ul className="teacher-admin__list">{teachers.map(teacher => <li key={teacher.id}>
            <strong>{teacher.displayName}</strong> <span>({teacher.login})</span>
            <p>{teacher.scopes.length ? teacher.scopes.map(row => row.group + ' · ' + row.subject).join('; ') : 'Нет назначений'}</p>
            <button type="button" disabled={busy} onClick={() => edit(teacher)} aria-label={'Назначения: ' + teacher.displayName}>Изменить назначения</button>
          </li>)}</ul>}
      </section>
    </div>
  </div>
}
