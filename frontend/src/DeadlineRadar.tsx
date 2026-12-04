import { useEffect, useImperativeHandle, useRef, useState, type FormEvent, type Ref } from 'react'
import DatePicker from './DatePicker'
import { api, errorMessage } from './api'

type Task = { id: number; title: string; subject: string; dueDate: string; completed: boolean }
type Draft = Pick<Task, 'title' | 'subject' | 'dueDate'>
type Filter = 'today' | 'week' | 'overdue' | 'all' | 'completed'
export type RadarActions = { addFromLesson: (subject: string) => void }
const endpoint = '/api/radar/tasks'
const tabs: [Filter, string][] = [
  ['today', 'Сегодня'], ['week', '7 дней'], ['overdue', 'Просрочено'], ['all', 'Все'], ['completed', 'Сданы'],
]
const dueFormat = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', timeZone: 'UTC' })
export function addDays(day: string, delta: number) {
  const d = new Date(day + 'T00:00:00Z')
  d.setUTCDate(d.getUTCDate() + delta)
  return d.toISOString().slice(0, 10)
}
const emptyDraft = (today: string): Draft => ({ title: '', subject: '', dueDate: today })

export default function DeadlineRadar({ token, today, ref }: { token: string; today: string; ref?: Ref<RadarActions> }) {
  const [tasks, setTasks] = useState<Task[]>([])
  const [filter, setFilter] = useState<Filter>('week')
  const [draft, setDraft] = useState(() => emptyDraft(today))
  const [editing, setEditing] = useState<Task | null>(null)
  const [deleting, setDeleting] = useState<Task | null>(null)
  const [formOpen, setFormOpen] = useState(false)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [loadError, setLoadError] = useState('')
  const [actionError, setActionError] = useState('')
  const [message, setMessage] = useState('')
  const [retry, setRetry] = useState(0)
  const titleField = useRef<HTMLInputElement>(null)
  const addButton = useRef<HTMLButtonElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  const originButton = useRef<HTMLElement | null>(null)
  useImperativeHandle(ref, () => ({
    addFromLesson(subject) {
      if (busy || loading || loadError) {
        heading.current?.focus()
        return
      }
      if (formOpen) {
        titleField.current?.focus()
        return
      }
      originButton.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
      openForm(null, subject)
    },
  }))
  const sixDays = addDays(today, 6)
  const tomorrow = addDays(today, 1)
  useEffect(() => {
    const controller = new AbortController()
    api<Task[]>(endpoint, { signal: controller.signal, cache: 'no-store' }, token)
      .then(rows => { if (!controller.signal.aborted) { setTasks(rows); setLoadError('') } })
      .catch(e => { if (!controller.signal.aborted) setLoadError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [retry, token])
  useEffect(() => { if (formOpen) titleField.current?.focus() }, [formOpen])

  function matches(task: Task, view: Filter) {
    if (view === 'completed') return task.completed
    if (task.completed) return false
    if (view === 'today') return task.dueDate === today
    if (view === 'week') return task.dueDate >= today && task.dueDate <= sixDays
    if (view === 'overdue') return task.dueDate < today
    return true
  }
  const visible = tasks.filter(task => matches(task, filter)).sort((a, b) => a.dueDate.localeCompare(b.dueDate) || a.id - b.id)
  const urgent = tasks.filter(task => !task.completed && task.dueDate <= tomorrow).length
  function openForm(task: Task | null, lessonSubject?: string) {
    setEditing(task)
    if (lessonSubject === undefined) originButton.current = null
    setDraft(task ? { title: task.title, subject: task.subject, dueDate: task.dueDate }
      : lessonSubject === undefined ? emptyDraft(today) : { title: '', subject: lessonSubject.trim().slice(0, 80), dueDate: '' })
    setActionError('')
    setDeleting(null)
    setFormOpen(true)
  }
  function closeForm() {
    setFormOpen(false)
    setEditing(null)
    const previous = originButton.current
    originButton.current = null
    requestAnimationFrame(() => (previous?.isConnected ? previous : addButton.current)?.focus())
  }
  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy) return
    const title = draft.title.trim()
    if (!title) { setActionError('Введите название задачи.'); return }
    if (!draft.dueDate || draft.dueDate < '2000-01-01' || draft.dueDate > '2100-12-31') {
      setActionError('Выберите дату дедлайна.'); return
    }
    setBusy(true); setActionError('')
    try {
      const url = editing ? endpoint + '/' + editing.id : endpoint
      const input = { ...draft, title, subject: draft.subject.trim(), ...(editing ? { completed: editing.completed } : {}) }
      const result = await api<Task>(url, { method: editing ? 'PUT' : 'POST', body: JSON.stringify(input) }, token)
      setTasks(rows => editing ? rows.map(task => task.id === result.id ? result : task) : [...rows, result])
      if (!matches(result, filter)) setFilter(result.completed ? 'completed' : result.dueDate < today ? 'overdue' : result.dueDate > sixDays ? 'all' : 'week')
      setMessage(editing ? 'Изменения сохранены.' : 'Задача добавлена.')
      closeForm()
    } catch (e) { setActionError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function toggle(task: Task) {
    if (busy) return
    setBusy(true); setActionError('')
    try {
      const { title, subject, dueDate } = task
      const updated = await api<Task>(endpoint + '/' + task.id,
        { method: 'PUT', body: JSON.stringify({ title, subject, dueDate, completed: !task.completed }) }, token)
      setTasks(rows => rows.map(item => item.id === updated.id ? updated : item))
      setMessage(updated.completed ? 'Отмечено как сданное.' : 'Задача снова в работе.')
      requestAnimationFrame(() => addButton.current?.focus())
    } catch (e) { setActionError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function postpone(task: Task) {
    if (busy || task.completed || task.dueDate > today || editing?.id === task.id || deleting?.id === task.id) return
    setBusy(true); setActionError(''); setMessage('')
    try {
      const { title, subject, completed } = task
      const updated = await api<Task>(endpoint + '/' + task.id,
        { method: 'PUT', body: JSON.stringify({ title, subject, dueDate: tomorrow, completed }) }, token)
      setTasks(rows => rows.map(item => item.id === updated.id ? updated : item))
      if (filter === 'today' || filter === 'overdue') setFilter(current => current === filter ? 'week' : current)
      setMessage('«' + updated.title + '»: срок перенесён на завтра.')
      requestAnimationFrame(() => heading.current?.focus())
    } catch (e) { setActionError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function remove() {
    if (busy || !deleting) return
    setBusy(true); setActionError('')
    try {
      await api<void>(endpoint + '/' + deleting.id, { method: 'DELETE' }, token)
      setTasks(rows => rows.filter(task => task.id !== deleting.id))
      setDeleting(null)
      setMessage('Задача удалена.')
      requestAnimationFrame(() => addButton.current?.focus())
    } catch (e) { setActionError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  return <section className="student-pane radar" aria-labelledby="student-radar-title">
    <div className="student-pane__heading">
      <div><p className="student-pane__kicker">ЛИЧНЫЕ ЗАДАЧИ</p><h3 id="student-radar-title" ref={heading} tabIndex={-1}>Deadline Radar</h3></div>
      <button ref={addButton} type="button" className="student-primary" disabled={busy || loading || Boolean(loadError)}
        onClick={() => formOpen ? closeForm() : openForm(null)} aria-expanded={formOpen}>{formOpen ? 'Свернуть' : '+ Задача'}</button>
    </div>
    <p className="homework-readonly">Здесь только ваши задачи. Их можно менять и переносить.</p>
    {!loading && !loadError && <p className="radar-summary">{urgent ? 'Горят задачи: ' + urgent : 'Нет дедлайнов сегодня и завтра.'} <span>Напоминания видны здесь.</span></p>}
    {loading && <p role="status">Загружаем задачи…</p>}
    {loadError && <div role="alert"><p>{loadError}</p><button type="button" onClick={() => { setLoading(true); setLoadError(''); setRetry(i => i + 1) }}>Повторить</button></div>}
    {actionError && <p role="alert">{actionError}</p>}
    <p className={'radar-feedback' + (message ? '' : ' sr-only')} role="status">{message}</p>
    {formOpen && <form className="radar-form" onSubmit={save} aria-label={editing ? 'Правка задачи' : 'Новая задача'}>
      <fieldset disabled={busy}>
        <label>Название<input ref={titleField} value={draft.title} maxLength={120} required onChange={e => setDraft({ ...draft, title: e.target.value })} placeholder="Например, сдать лабу 6" /></label>
        <label>Предмет (необязательно)<input value={draft.subject} maxLength={80} onChange={e => setDraft({ ...draft, subject: e.target.value })} placeholder="ООП" /></label>
        <DatePicker label="К какому дню" value={draft.dueDate} today={today} min="2000-01-01" max="2100-12-31" required disabled={busy}
          onChange={value => setDraft(current => ({ ...current, dueDate: value }))} />
        <div className="radar-date-shortcuts" role="group" aria-label="Быстрый выбор срока">
          <button type="button" onClick={() => setDraft({ ...draft, dueDate: today })}>Сегодня</button>
          <button type="button" onClick={() => setDraft({ ...draft, dueDate: tomorrow })}>Завтра</button>
          <button type="button" onClick={() => setDraft({ ...draft, dueDate: addDays(today, 7) })}>Через неделю</button>
        </div>
      </fieldset>
      <div className="radar-actions"><button type="submit" className="student-primary" disabled={busy}>Сохранить задачу</button>
        <button type="button" disabled={busy} onClick={closeForm}>Отмена</button></div>
    </form>}
    {!loading && !loadError && <>
      <div className="radar-tabs" role="group" aria-label="Срок задач">{tabs.map(([value, name]) =>
        <button key={value} type="button" aria-pressed={filter === value} onClick={() => setFilter(value)}>{name}</button>)}</div>
      {!visible.length && <p className="student-empty">{filter === 'completed' ? 'Пока ничего не отмечено как сданное.' : 'Задач в этом списке нет.'}</p>}
      <ul className="radar-list">{visible.map(task => <li key={task.id}>
        <div className="radar-task__title"><strong>{task.title}</strong>{task.subject && <span>{task.subject}</span>}
          <span className={'radar-due' + (!task.completed && task.dueDate <= tomorrow ? ' radar-due--soon' : '')}>
            <time dateTime={task.dueDate}>{dueFormat.format(new Date(task.dueDate + 'T00:00:00Z'))}</time>
            {!task.completed && task.dueDate < today ? ' · просрочено' : !task.completed && task.dueDate === today ? ' · сегодня' : !task.completed && task.dueDate === tomorrow ? ' · завтра' : ''}
          </span>
        </div>
        <div className="radar-actions">
          <button type="button" disabled={busy} onClick={() => void toggle(task)}>{task.completed ? 'Вернуть' : 'Сдано'}<span className="sr-only">{' ' + task.title}</span></button>
          {!task.completed && task.dueDate <= today && <button type="button"
            disabled={busy || editing?.id === task.id || deleting?.id === task.id}
            onClick={() => void postpone(task)}>На завтра<span className="sr-only">{': ' + task.title}</span></button>}
          <button type="button" disabled={busy} onClick={() => openForm(task)}>Изменить<span className="sr-only">{' ' + task.title}</span></button>
          <button type="button" disabled={busy} onClick={() => { setDeleting(task); setActionError('') }}>Удалить<span className="sr-only">{' ' + task.title}</span></button>
        </div>
        {deleting?.id === task.id && <div className="radar-actions" role="group" aria-label="Подтверждение удаления задачи">
          <span>Удалить задачу?</span><button type="button" disabled={busy} onClick={() => void remove()}>Да, удалить</button>
          <button type="button" disabled={busy} onClick={() => setDeleting(null)}>Нет</button>
        </div>}
      </li>)}</ul>
    </>}
  </section>
}
