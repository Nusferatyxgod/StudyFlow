import { useEffect, useState, type FormEvent } from 'react'
import { api, errorMessage } from './api'
import DatePicker from './DatePicker'
import { addDays } from './DeadlineRadar'
import './StudentProfile.css'
import './Submission.css'

type Scope = { group: string; subject: string }
type SubmissionMode = 'in_person' | 'file'
type Submission = { fileName: string; sizeBytes: number; submittedAt: string }
type TeacherSubmission = Submission & { id: number; studentName: string }
type Assignment = Scope & { id: number; title: string; instructions: string; dueDate: string; estimatedMinutes: number; teacherName: string; completed: boolean; submissionMode?: SubmissionMode; submission?: Submission | null }
type Day = { date: string; count: number; minutes: number }
type Workload = { date: string; existingCount: number; existingMinutes: number; projectedMinutes: number; overloaded: boolean; alternatives: Day[] }
const root = '/api/radar/teacher'
const endpoint = root + '/assignments'
const limit = 50 * 1024 * 1024
const assignmentRoot = '/api/radar/group-assignments'
const submissionDate = new Intl.DateTimeFormat('ru-RU', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'Europe/Moscow' })
function submissionText(item: Submission) {
  return Math.max(1, Math.ceil(item.sizeBytes / 1024)) + ' КБ · ' + submissionDate.format(new Date(item.submittedAt)) + ' МСК'
}
async function downloadFile(url: string, fileName: string, token: string) {
  const response = await fetch(url, { headers: { Authorization: 'Bearer ' + token }, cache: 'no-store' })
  if (!response.ok) throw new Error('Не удалось скачать файл. Обновите список и попробуйте снова.')
  const objectUrl = URL.createObjectURL(await response.blob())
  const link = document.createElement('a')
  link.download = fileName
  link.href = objectUrl
  document.body.append(link)
  link.click()
  link.remove()
  setTimeout(() => URL.revokeObjectURL(objectUrl), 30_000)
}
const format = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', timeZone: 'UTC' })
const dayText = (value: string) => format.format(new Date(value + 'T00:00:00Z'))
function moscowDay() {
  return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date())
}
function duration(minutes: number) {
  return [Math.floor(minutes / 60) ? Math.floor(minutes / 60) + ' ч' : '', minutes % 60 ? minutes % 60 + ' мин' : ''].filter(Boolean).join(' ') || '0 мин'
}

export default function TeacherHomework({ token }: { token: string }) {
  const [scopes, setScopes] = useState<Scope[]>([])
  const [assignments, setAssignments] = useState<Assignment[]>([])
  const [scopeIndex, setScopeIndex] = useState('')
  const [title, setTitle] = useState('')
  const [instructions, setInstructions] = useState('')
  const today = moscowDay()
  const latestDate = addDays(today, 90)
  const [dueDate, setDueDate] = useState(() => addDays(today, 1))
  const [minutes, setMinutes] = useState('45')
  const [submissionMode, setSubmissionMode] = useState<SubmissionMode>('in_person')
  const [preview, setPreview] = useState<Workload | null>(null)
  const [busy, setBusy] = useState(false)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [withdraw, setWithdraw] = useState<number | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    const options = { signal: controller.signal, cache: 'no-store' as const }
    Promise.all([api<Scope[]>('/api/auth/teaching-scopes', options, token), api<Assignment[]>(endpoint, options, token)])
      .then(([allowed, rows]) => {
        if (controller.signal.aborted) return
        setScopes(allowed); setAssignments(rows)
        if (allowed.length === 1) setScopeIndex('0')
      }).catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [token])
  const scope = scopeIndex === '' ? undefined : scopes[Number(scopeIndex)]
  const estimatedMinutes = Number(minutes)
  const valid = Boolean(scope && dueDate >= today && dueDate <= latestDate && Number.isInteger(estimatedMinutes) && estimatedMinutes >= 5 && estimatedMinutes <= 480)
  async function check(date = dueDate) {
    if (!scope || !valid || busy) return
    setBusy(true); setError(''); setMessage(''); setPreview(null)
    try {
      setPreview(await api<Workload>(root + '/workload', { method: 'POST', body: JSON.stringify({ ...scope, estimatedMinutes, dueDate: date }) }, token))
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function publish(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!scope || !valid || !title.trim() || !preview || busy) return
    setBusy(true); setError(''); setMessage('')
    try {
      const saved = await api<Assignment>(endpoint, { method: 'POST', body: JSON.stringify({ ...scope, dueDate, title, instructions, estimatedMinutes, submissionMode }) }, token)
      setAssignments(rows => [saved, ...rows]); setTitle(''); setInstructions(''); setSubmissionMode('in_person'); setPreview(null)
      setMessage('Задание опубликовано для ' + saved.group + '.')
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function remove(id: number) {
    if (busy) return
    setBusy(true); setError(''); setMessage('')
    try {
      await api<void>(endpoint + '/' + id, { method: 'DELETE' }, token)
      setAssignments(rows => rows.filter(row => row.id !== id)); setWithdraw(null); setPreview(null)
      setMessage('Задание снято с публикации.')
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  return <div className="student-profile__body homework-layout">
    <section className="student-pane">
      <h2>Выдать домашнее задание</h2>
      {error && <p role="alert">{error}</p>}{message && <p role="status" className="radar-feedback">{message}</p>}
      {loading ? <p role="status">Загружаем…</p> : !scopes.length ? <p>Нет закреплённых групп и предметов. Обратитесь к администратору StudyFlow.</p> :
        <form className="radar-form" onSubmit={publish}>
          <fieldset disabled={busy}>
            <label>Группа и предмет<select required value={scopeIndex} onChange={e => { setScopeIndex(e.target.value); setPreview(null) }}>
              <option value="">Выбрать</option>{scopes.map((row, i) => <option key={i} value={i}>{row.group} · {row.subject}</option>)}
            </select></label>
            <label>Название<input value={title} onChange={e => setTitle(e.target.value)} required maxLength={120} /></label>
            <label>Что нужно сделать<textarea value={instructions} onChange={e => setInstructions(e.target.value)} maxLength={1200} rows={3} /></label>
            <DatePicker label="Срок сдачи" required today={today} min={today} max={latestDate} disabled={busy}
              value={dueDate} onChange={value => { setDueDate(value); setPreview(null) }} />
            <label>Как сдавать<select value={submissionMode}
              onChange={event => setSubmissionMode(event.target.value === 'file' ? 'file' : 'in_person')}>
              <option value="in_person">Лично преподавателю</option>
              <option value="file">Загрузить файл в StudyFlow</option>
            </select></label>
            <label>Время на ДЗ, минут<input type="number" min={5} max={480} step={1} required value={minutes}
              onChange={e => { setMinutes(e.target.value); setPreview(null) }} /></label>
            <button type="button" disabled={!valid} onClick={() => void check()}>Проверить нагрузку</button>
          </fieldset>
          {preview && <div className={'homework-load' + (preview.overloaded ? ' homework-load--heavy' : '')} aria-label="Нагрузка группы">
            <strong>{dayText(preview.date)}: {duration(preview.projectedMinutes)} с новым ДЗ</strong>
            <p>Без него: {duration(preview.existingMinutes)} · заданий: {preview.existingCount}.</p>
            {preview.overloaded && <p>На эту дату уже набирается больше 3 часов. Это подсказка, а не запрет.</p>}
            {preview.overloaded && preview.alternatives.length > 0 && <div className="radar-date-shortcuts" aria-label="Более свободные даты">
              {preview.alternatives.map(day => <button key={day.date} type="button" disabled={busy}
                onClick={() => { setDueDate(day.date); void check(day.date) }}>{dayText(day.date)} · {duration(day.minutes + estimatedMinutes)}</button>)}
            </div>}
            <small>Сумма оценок заданий со сроком на этот день, без пар и личных задач.</small>
          </div>}
          <p><small>Текст увидят в кабинете при выборе этой группы. Не указывайте персональные данные студентов.</small></p>
          <button type="submit" className="student-primary" disabled={busy || !valid || !preview}>Опубликовать ДЗ</button>
        </form>}
    </section>
    <section className="student-pane"><h2>Мои опубликованные задания</h2>
      {!assignments.length && !loading && <p>Пока ничего не опубликовано.</p>}
      <ul className="radar-list">{assignments.map(row => <li key={row.id}>
        <AssignmentText item={row} teacherView />
        {row.submissionMode === 'file' && <TeacherSubmissions assignment={row} token={token} />}
        {withdraw === row.id ? <div className="radar-actions">
          <button type="button" disabled={busy} onClick={() => void remove(row.id)}>Да, снять</button>
          <button type="button" disabled={busy} onClick={() => setWithdraw(null)}>Отмена</button>
        </div> : <button type="button" disabled={busy} onClick={() => setWithdraw(row.id)}>Снять с публикации<span className="sr-only">{' ' + row.title}</span></button>}
      </li>)}</ul>
    </section>
  </div>
}

function AssignmentText({ item, teacherView = false }: { item: Assignment; teacherView?: boolean }) {
  return <div className="radar-task__title"><strong>{item.title}</strong>
    <span>{item.subject} · {teacherView ? item.group : item.teacherName}</span>
    <span><time dateTime={item.dueDate}>{dayText(item.dueDate)}</time> · {duration(item.estimatedMinutes)}</span>
    <span>Сдача: {item.submissionMode === 'file' ? 'файлом в StudyFlow' : 'лично преподавателю'}</span>
    {item.instructions && <p className="homework-instructions">{item.instructions}</p>}
  </div>
}

type AssignmentFilter = 'today' | 'week' | 'overdue' | 'all' | 'completed'
const assignmentFilters: [AssignmentFilter, string][] = [
  ['today', 'Сегодня'], ['week', '7 дней'], ['overdue', 'Просрочено'], ['all', 'Все'], ['completed', 'Выполнено'],
]

export function GroupHomework({ token, group, today }: { token: string; group: string | null; today: string }) {
  const [items, setItems] = useState<Assignment[]>([])
  const [error, setError] = useState('')
  const [actionError, setActionError] = useState('')
  const [loading, setLoading] = useState(Boolean(group))
  const [retry, setRetry] = useState(0)
  const [busy, setBusy] = useState<number | null>(null)
  const [filter, setFilter] = useState<AssignmentFilter>('week')
  const [message, setMessage] = useState('')
  useEffect(() => {
    if (!group) return
    const controller = new AbortController()
    api<Assignment[]>('/api/radar/group-assignments', { signal: controller.signal, cache: 'no-store' }, token)
      .then(rows => { if (!controller.signal.aborted) setItems(rows) })
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => controller.abort()
  }, [group, token, retry])
  const tomorrow = addDays(today, 1)
  const endOfWeek = addDays(today, 6)
  const completed = (item: Assignment) => item.submissionMode === 'file' ? Boolean(item.submission) : item.completed
  const urgent = items.filter(item => !completed(item) && item.dueDate <= tomorrow).length
  const visible = items.filter(item => {
    if (filter === 'all') return true
    if (filter === 'completed') return completed(item)
    if (completed(item)) return false
    if (filter === 'today') return item.dueDate === today
    if (filter === 'overdue') return item.dueDate < today
    return item.dueDate >= today && item.dueDate <= endOfWeek
  })
  async function toggle(item: Assignment) {
    if (busy !== null) return
    setBusy(item.id); setActionError(''); setMessage('')
    const completed = !item.completed
    try {
      await api<void>('/api/radar/group-assignments/' + item.id + '/progress',
        { method: 'PUT', body: JSON.stringify({ completed }) }, token)
      setItems(rows => rows.map(row => row.id === item.id ? { ...row, completed } : row))
      setMessage(completed ? 'Отмечено как выполненное.' : 'Задание снова в списке невыполненных.')
      if (filter !== 'all') requestAnimationFrame(() => document.getElementById('homework-filter-' + filter)?.focus())
    } catch (e) { setActionError(errorMessage(e)) }
    finally { setBusy(null) }
  }
  return <section className="student-pane group-homework" aria-labelledby="student-homework-title">
    <p className="student-pane__kicker">ДЗ ОТ ПРЕПОДАВАТЕЛЕЙ{group ? ' · ' + group : ''}</p>
    <h3 id="student-homework-title">Deadline Radar</h3>
    <p className="homework-readonly">Задания и сроки меняет преподаватель. Для личной сдачи отметка «Выполнено» остаётся только у вас.</p>
    {!group ? <p className="student-empty">Выберите группу, чтобы увидеть её задания.</p> :
      loading ? <p role="status">Загружаем задания…</p> : error ? <div><p role="alert">{error}</p><button type="button"
        onClick={() => { setError(''); setLoading(true); setRetry(x => x + 1) }}>Повторить</button></div> : <>
        <p className="radar-summary">{urgent ? 'Просрочено или пора сдавать до завтра: ' + urgent : 'Нет просроченных заданий и сроков на сегодня или завтра.'}</p>
        <div className="radar-tabs" role="group" aria-label="Сроки заданий">{assignmentFilters.map(([value, name]) =>
          <button type="button" key={value} id={'homework-filter-' + value} aria-pressed={filter === value} onClick={() => setFilter(value)}>{name}</button>)}</div>
        {actionError && <p role="alert">{actionError}</p>}
        <p className={message ? 'radar-feedback' : 'sr-only'} role="status">{message}</p>
        {!visible.length && <p className="student-empty">{items.length ? 'Заданий в этом списке нет.' : 'Преподаватели ещё не добавили задания для этой группы.'}</p>}
        <ul className="radar-list">{visible.map(item => <li key={item.id}>
          <AssignmentText item={item} />
          {item.submissionMode === 'file' ? <StudentSubmission assignment={item} token={token}
            onSaved={submission => {
              setItems(rows => rows.map(row => row.id === item.id ? { ...row, submission } : row))
              setMessage(item.submission ? 'Файл заменён.' : 'Файл сдан преподавателю.')
              if (!item.submission && filter !== 'all' && filter !== 'completed') {
                requestAnimationFrame(() => {
                  const activeTab = document.getElementById('homework-filter-' + filter)
                  if (document.activeElement === document.body && activeTab?.getAttribute('aria-pressed') === 'true') activeTab.focus()
                })
              }
            }} />
          : <div className="radar-actions">
            {item.completed ? <span>Выполнено</span> : item.dueDate <= tomorrow &&
              <span className="radar-due radar-due--soon">{item.dueDate < today ? 'Просрочено' : item.dueDate === today ? 'Сегодня' : 'Завтра'}</span>}
            <button type="button" disabled={busy !== null} onClick={() => void toggle(item)}>
              {item.completed ? 'Снять отметку' : 'Отметить выполненным'}<span className="sr-only">{': ' + item.title}</span>
            </button>
          </div>}
        </li>)}</ul>
      </>}
  </section>
}

function TeacherSubmissions({ assignment, token }: { assignment: Assignment; token: string }) {
  const [rows, setRows] = useState<TeacherSubmission[] | null>(null)
  const [loading, setLoading] = useState(false)
  const [busy, setBusy] = useState<number | null>(null)
  const [error, setError] = useState('')
  const url = endpoint + '/' + assignment.id + '/submissions'
  async function load() {
    setLoading(true); setError('')
    try { setRows(await api<TeacherSubmission[]>(url, { cache: 'no-store' }, token)) }
    catch (e) { setError(errorMessage(e)) }
    finally { setLoading(false) }
  }
  async function download(row: TeacherSubmission) {
    setBusy(row.id); setError('')
    try { await downloadFile(url + '/' + row.id + '/file', row.fileName, token) }
    catch (e) { setError(errorMessage(e)) }
    finally { setBusy(null) }
  }
  return <details className="homework-submission" onToggle={event => { if (event.currentTarget.open && !loading && rows === null) void load() }}>
    <summary>Сданные работы<span className="sr-only">{': ' + assignment.title}</span></summary>
    {error && <p role="alert">{error}</p>}
    {loading && <p role="status">Загружаем работы…</p>}
    {rows?.length === 0 && !loading && <p>Пока нет сданных файлов.</p>}
    {!!rows?.length && <ul>{rows.map(row => <li key={row.id}>
      <strong>{row.studentName}</strong> · {row.fileName} · {submissionText(row)}
      <button type="button" disabled={busy !== null} onClick={() => void download(row)}>Скачать<span className="sr-only">{': ' + row.fileName}</span></button>
    </li>)}</ul>}
    <button type="button" disabled={loading || busy !== null} onClick={() => void load()}>Обновить список</button>
  </details>
}

function StudentSubmission({ assignment, token, onSaved }: { assignment: Assignment; token: string; onSaved: (item: Submission) => void }) {
  const [file, setFile] = useState<File | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const url = assignmentRoot + '/' + assignment.id + '/submission'
  const saved = assignment.submission
  async function upload(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!file || busy) return
    if (!file.size || file.size > limit) { setError('Выберите непустой файл не больше 50 МБ.'); return }
    const form = event.currentTarget
    const body = new FormData()
    body.append('file', file)
    setBusy(true); setError('')
    try {
      const result = await api<Submission>(url, { method: 'POST', body }, token)
      setFile(null); form.reset()
      onSaved(result)
    } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  async function download() {
    if (!saved || busy) return
    setBusy(true); setError('')
    try { await downloadFile(url, saved.fileName, token) }
    catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false) }
  }
  return <div className="homework-submission">
    {saved && <p><strong>Файл сдан:</strong> {saved.fileName} · {submissionText(saved)}{' '}
      <button type="button" disabled={busy} onClick={() => void download()}>Скачать свой файл</button></p>}
    <form onSubmit={upload}>
      <label>{saved ? 'Выбрать другой файл (до 50 МБ)' : 'Выбрать файл для сдачи (до 50 МБ)'}
        <input type="file" disabled={busy} onChange={event => {
          const selected = event.target.files?.[0] ?? null
          setFile(selected); setError(selected && (!selected.size || selected.size > limit) ? 'Выберите непустой файл не больше 50 МБ.' : '')
        }}/>
      </label>
      <button type="submit" disabled={busy || !file || !file.size || file.size > limit}>{saved ? 'Заменить файл' : 'Отправить файл'}</button>
    </form>
    {error && <p role="alert">{error}</p>}
  </div>
}
