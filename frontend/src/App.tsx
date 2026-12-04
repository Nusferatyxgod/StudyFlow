import { useCallback, useEffect, useId, useRef, useState, useSyncExternalStore, type MouseEvent, type ReactNode } from 'react'
import './App.css'
import CatalogPanel, { type Session } from './CatalogPanel'
import { api, ApiError, errorMessage } from './api'
import { lessonKindLabel } from './lessonKind'
import { mondayOf } from './academicWeek'

type Route = 'schedule' | 'planner' | 'catalog' | 'student'
const paths: Record<Route, string> = { schedule: '/schedule', planner: '/planner', catalog: '/catalog', student: '/student' }
function routeFromLocation(): Route {
  const path = window.location.pathname.replace(/\/+$/, '')
  return path === paths.planner ? 'planner' : path === paths.catalog ? 'catalog' : path === paths.student ? 'student' : 'schedule'
}

type Lesson = { id: number; group: string; day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; participants?: { group: string; subgroup: number }[]; kind?: string; weekType?: string; pairNumber?: number; isReplacement?: boolean; replacementStatus?: string }
async function getJson<T>(url: string, signal: AbortSignal): Promise<T> {
  const response = await fetch(url, { signal })
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  return response.json() as Promise<T>
}
type QuickPeriod = 'all' | 'today' | 'week' | 'day' | 'custom'
const savedGroupKey = 'studyflow.schedule.groups'
function readSavedGroups(): string[] {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(savedGroupKey) ?? '[]')
    return Array.isArray(stored) ? stored.filter((value): value is string => typeof value === 'string') : []
  } catch { return [] }
}

const weekDays = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс']
const monthName = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric', timeZone: 'UTC' })
const fullDayName = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric', weekday: 'long', timeZone: 'UTC' })
function moscowToday() {
  const parts = new Intl.DateTimeFormat('en', { timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(new Date())
  return ['year', 'month', 'day'].map(type => parts.find(part => part.type === type)?.value).join('-')
}
const utcDate = (day: string) => new Date(day + 'T00:00:00Z')
const isoDay = (date: Date) => date.toISOString().slice(0, 10)
function shiftDate(day: string, days: number) {
  const date = utcDate(day)
  date.setUTCDate(date.getUTCDate() + days)
  return isoDay(date)
}

const compactSchedule = '(max-width: 600px)'
function trackCompactSchedule(change: () => void) {
  const media = window.matchMedia(compactSchedule)
  media.addEventListener('change', change)
  return () => media.removeEventListener('change', change)
}
function compactScheduleMatches() { return window.matchMedia(compactSchedule).matches }

function ScheduleSheet({ id, title, onDismiss, children }: { id: string; title: string; onDismiss: () => void; children: ReactNode }) {
  const dialog = useRef<HTMLDialogElement>(null)
  const titleId = useId()
  useEffect(() => {
    const element = dialog.current
    if (!element) return
    element.showModal()
    return () => element.close()
  }, [])
  return <dialog id={id} ref={dialog} className="schedule-sheet" aria-labelledby={titleId}
    onCancel={event => { event.preventDefault(); onDismiss() }}
    onClick={event => { if (event.target === event.currentTarget) onDismiss() }}>
    <div className="schedule-sheet__inner">
      <div className="schedule-sheet__heading">
        <h2 id={titleId}>{title}</h2>
        <button type="button" className="schedule-sheet__close" aria-label="Закрыть окно" onClick={onDismiss}>×</button>
      </div>
      {children}
    </div>
  </dialog>
}

function MonthCalendar({ today, month, from, to, onMonth, onDay, id, range }: {
  today: string; month: string; from: string; to: string; onMonth: (month: string) => void; onDay: (day: string) => void
  id?: string; range?: boolean
}) {
  const monthStart = month + '-01'
  const first = utcDate(monthStart)
  const gridStart = isoDay(mondayOf(monthStart))
  const last = utcDate(monthStart)
  last.setUTCMonth(last.getUTCMonth() + 1, 0)
  const days = 7 * Math.ceil(((first.getUTCDay() + 6) % 7 + last.getUTCDate()) / 7)
  const grid = useRef<HTMLDivElement>(null)
  function navigate(step: number) {
    const next = utcDate(monthStart)
    next.setUTCMonth(next.getUTCMonth() + step)
    onMonth(isoDay(next).slice(0, 7))
  }
  return <div id={id} className={range ? 'range-calendar__month' : 'student-calendar__month'} role="group"
    aria-label={range ? 'Календарь периода' : 'Выбор даты расписания'}>
    <div className="student-calendar__month-title">
      <button type="button" aria-label="Предыдущий месяц" onClick={() => navigate(-1)}>‹</button>
      <strong aria-live="polite">{monthName.format(first)}</strong>
      <button type="button" aria-label="Следующий месяц" onClick={() => navigate(1)}>›</button>
    </div>
    <div className="student-calendar__month-grid" ref={grid} onKeyDown={event => {
      if (!(event.target instanceof HTMLButtonElement) || !event.target.dataset.date) return
      const step = event.key === 'ArrowLeft' ? -1 : event.key === 'ArrowRight' ? 1 :
        event.key === 'ArrowUp' ? -7 : event.key === 'ArrowDown' ? 7 : 0
      if (!step) return
      const day = shiftDate(event.target.dataset.date, step)
      const next = grid.current?.querySelector<HTMLButtonElement>('[data-date="' + day + '"]')
      if (next) { event.preventDefault(); next.focus() }
    }}>
      {weekDays.map(name => <span key={name} aria-hidden="true">{name}</span>)}
      {Array.from({ length: days }, (_, offset) => {
        const day = shiftDate(gridStart, offset)
        return <button key={day} type="button" aria-label={fullDayName.format(utcDate(day))} data-date={day}
          aria-pressed={range ? day === from || day === to : Boolean(from && from === to && day === from)}
          aria-current={day === today ? 'date' : undefined}
          data-range={Boolean(from && to && from !== to && (range ? from < day && day < to : from <= day && day <= to)) || undefined}
          data-other-month={!day.startsWith(month) || undefined} onClick={() => onDay(day)}>{Number(day.slice(8))}</button>
      })}
    </div>
  </div>
}

const shortPeriodDate = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', timeZone: 'UTC' })
function periodLabel(from: string, to: string) {
  const label = (day: string) => shortPeriodDate.format(utcDate(day))
  if (!from) return 'Все даты'
  return from === to || !to ? label(from) : label(from) + ' – ' + label(to)
}
function ScheduleDateRange({ today, from, to, onApply }: {
  today: string; from: string; to: string; onApply: (from: string, to: string) => void
}) {
  const [open, setOpen] = useState(false)
  const [first, setFirst] = useState(from)
  const [last, setLast] = useState(to)
  const [month, setMonth] = useState((from || today).slice(0, 7))
  const id = useId()
  const trigger = useRef<HTMLButtonElement>(null)
  function close() {
    setOpen(false)
    trigger.current?.focus()
  }
  function apply(start: string, end: string) {
    close()
    onApply(start, end)
  }
  function select(day: string) {
    if (!first || last) { setFirst(day); setLast('') }
    else if (day < first) { setFirst(day); setLast(first) }
    else setLast(day)
    if (!day.startsWith(month)) setMonth(day.slice(0, 7))
  }
  return <div className="range-calendar">
    <button ref={trigger} type="button" className="range-calendar__trigger" aria-label="Период" aria-expanded={open}
      aria-controls={open ? id : undefined} onClick={() => {
        if (!open) { setFirst(from); setLast(to); setMonth((from || today).slice(0, 7)) }
        setOpen(!open)
      }}>
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
        <rect x="3.5" y="5.5" width="17" height="15" rx="2.5"/><path d="M7.5 3.5v4m9-4v4m-13 3h17m-12 5h7"/>
      </svg>
      <span><strong>Период</strong><small>{periodLabel(from, to)}</small></span><i aria-hidden="true">⌄</i>
    </button>
    {open && <div id={id} className="range-calendar__panel" role="group" aria-label="Выбор периода"
      onKeyDown={event => { if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); close() } }}>
      <div className="range-calendar__info"><strong>{periodLabel(first, last)}</strong>
        <small aria-live="polite">{last ? 'Примени период или выбери новое начало' : !first ? 'Выбери начало периода' : 'Выбери последний день или примени один день'}</small></div>
      <MonthCalendar today={today} from={first} to={last} month={month} onMonth={setMonth} onDay={select} range />
      <div className="range-calendar__actions">
        <button type="button" onClick={() => apply('', '')}>Все даты</button>
        <button type="button" onClick={() => { setFirst(today); setLast(''); setMonth(today.slice(0, 7)) }}>Сегодня</button>
        <button type="button" className="range-calendar__apply" disabled={!first} onClick={() => apply(first, last || first)}>Применить</button>
      </div>
    </div>}
  </div>
}

function StudentCalendar({ today, from, to, onDay, compact, before }: {
  today: string; from: string; to: string; onDay: (day: string) => void; compact: boolean; before?: ReactNode
}) {
  const selected = from && from === to ? from : ''
  const anchor = from || today
  const week = isoDay(mondayOf(anchor))
  const id = useId()
  const shell = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const [open, setOpen] = useState(false)
  const [month, setMonth] = useState(anchor.slice(0, 7))
  const isInRange = (day: string) => Boolean(!selected && from && to && day >= from && day <= to)

  useEffect(() => {
    if (!open || compact) return
    const dismiss = (event: PointerEvent) => {
      if (event.target instanceof Node && !shell.current?.contains(event.target)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => document.removeEventListener('pointerdown', dismiss)
  }, [open, compact])

  function dismissMonth() {
    setOpen(false)
    requestAnimationFrame(() => trigger.current?.focus())
  }
  function selectDay(day: string, fromMonth: boolean) {
    onDay(day)
    if (fromMonth) dismissMonth()
    else setOpen(false)
  }
  const monthContent = <MonthCalendar id={compact ? undefined : id} today={today} from={from} to={to} month={month}
    onMonth={setMonth} onDay={day => selectDay(day, true)} />

  return <div ref={shell} className={compact ? 'student-calendar is-compact' : 'student-calendar'} onKeyDown={event => {
    if (event.key === 'Escape' && open && !compact) {
      event.preventDefault()
      dismissMonth()
    }
  }}>
    <div className="student-calendar__heading">
      {compact ? before : <strong>{monthName.format(utcDate(anchor))}</strong>}
      <button ref={trigger} type="button" className="student-calendar__trigger" aria-label="Открыть календарь расписания"
        aria-expanded={open} aria-controls={open ? id : undefined} aria-haspopup={compact ? 'dialog' : undefined} onClick={() => {
          if (!open) setMonth(anchor.slice(0, 7))
          setOpen(!open)
        }}>
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
          <rect x="3.5" y="5.5" width="17" height="15" rx="2.5"/><path d="M7.5 3.5v4m9-4v4m-13 3h17m-12 4h3m2 0h3m-8 3h3"/>
        </svg>
        Календарь
      </button>
    </div>
    {!compact && <div className="student-calendar__strip" role="group" aria-label="Дни выбранной недели">
      {weekDays.map((name, offset) => {
        const day = shiftDate(week, offset)
        return <button key={day} type="button" aria-label={fullDayName.format(utcDate(day))} aria-pressed={day === selected}
          aria-current={day === today ? 'date' : undefined} data-range={isInRange(day) || undefined} onClick={() => selectDay(day, false)}>
          <small>{name}</small><strong>{Number(day.slice(8))}</strong>
        </button>
      })}
    </div>}
    {compact && selected && <p className="student-calendar__selection" aria-label="Выбранная дата">{fullDayName.format(utcDate(selected))}</p>}
    {open && (compact ? <ScheduleSheet id={id} title="Календарь" onDismiss={dismissMonth}>{monthContent}</ScheduleSheet> : monthContent)}
  </div>
}

function App() {
  const compact = useSyncExternalStore(trackCompactSchedule, compactScheduleMatches, () => false)
  const [filterOpen, setFilterOpen] = useState(false)
  const filterTrigger = useRef<HTMLButtonElement>(null)
  const filterId = useId()
  function dismissFilters() {
    setFilterOpen(false)
    requestAnimationFrame(() => filterTrigger.current?.focus())
  }
  const [groups, setGroups] = useState<string[]>([])
  const [savedGroups, setSavedGroups] = useState(readSavedGroups)
  const [otherSelected, setOtherSelected] = useState<string[]>([])
  const [kind, setKind] = useState<'groups' | 'teachers' | 'rooms'>('groups')
  const selected = kind === 'groups' ? savedGroups : otherSelected
  const setSelected = kind === 'groups' ? setSavedGroups : setOtherSelected
  const [quickPeriod, setQuickPeriod] = useState<QuickPeriod>('all')
  const today = moscowToday()
  const [query, setQuery] = useState('')
  const [resourceSearch, setResourceSearch] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [page, setPage] = useState(1)
  const [total, setTotal] = useState(0)
  const [lessons, setLessons] = useState<Lesson[]>([])
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(true)
  const [large, setLarge] = useState(false)
  const [requestedView, setView] = useState(routeFromLocation)
  const [session, setSession] = useState<Session | null>(null)
  const [restored, setRestored] = useState(false)
  const [sessionError, setSessionError] = useState('')
  const staff = session?.user.role === 'dispatcher' || session?.user.role === 'admin'
  const view = !session || requestedView === 'schedule' ? requestedView
    : staff ? requestedView === 'student' ? 'catalog' : requestedView : 'student'
  const changeSession = useCallback((value: Session | null) => { setSession(value); setSessionError('') }, [])
  const [retry, setRetry] = useState(0)
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    try { localStorage.setItem(savedGroupKey, JSON.stringify(savedGroups)) } catch { /* browsing still works without storage */ }
  }, [savedGroups])
  useEffect(() => {
    const controller = new AbortController()
    try { window.sessionStorage.removeItem('studyflow:session:v1') } catch { /* Storage may be disabled. */ }
    api<Session>('/api/auth/resume', { signal: controller.signal, cache: 'no-store' })
      .then(result => { if (!controller.signal.aborted) setSession(result) })
      .catch(e => { if (!controller.signal.aborted && !(e instanceof ApiError && e.status === 401)) setSessionError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setRestored(true) })
    return () => controller.abort()
  }, [])
  useEffect(() => {
    if (requestedView !== view) {
      window.history.replaceState(null, '', paths[view])
      setView(view)
    }
  }, [requestedView, view])
  useEffect(() => {
    function onPopState() {
      const route = routeFromLocation()
      setView(route)
      setFilterOpen(false)
      if (route === 'schedule') {
        setError('')
        setLoading(true)
        setRetry(value => value + 1)
      }
    }
    window.addEventListener('popstate', onPopState)
    return () => window.removeEventListener('popstate', onPopState)
  }, [])
  useEffect(() => {
    const page = view === 'schedule' ? 'Расписание' : !session ? 'Вход' : view === 'planner' ? 'Составитель' : view === 'catalog' ? 'Справочники' : 'Личный кабинет'
    document.title = page + ' · StudyFlow'
  }, [view, session])
  useEffect(() => {
    if (view !== 'schedule') return
    const controller = new AbortController()
    getJson<{ notice: string | null }>('/api/public/notice', controller.signal).then(data => setNotice(data.notice)).catch(() => { if (!controller.signal.aborted) setNotice('Сведения о проверке опубликованного расписания временно недоступны.') })
    return () => controller.abort()
  }, [view, retry])
  useEffect(() => {
    if (view !== 'schedule') return
    const controller = new AbortController()
    getJson<string[]>(`/api/public/resources?kind=${kind}`, controller.signal).then(setGroups)
      .catch(() => { if (!controller.signal.aborted) setError('Не удалось загрузить список для выбора.') })
    return () => controller.abort()
  }, [view, kind, retry])
  useEffect(() => {
    if (view !== 'schedule') return
    const controller = new AbortController()
    const timer = setTimeout(() => {
      const params = new URLSearchParams({ kind, q: query, from, to, page: String(page) })
      selected.forEach(name => params.append('resource', name))
      getJson<{ total: number; lessons: Lesson[] }>(`/api/public/search?${params}`, controller.signal).then(data => {
        setLessons(data.lessons); setTotal(data.total); setLoading(false)
      }).catch(() => { if (!controller.signal.aborted) { setError('Расписание временно недоступно. Проверьте даты и повторите.'); setLoading(false) } })
    }, 250)
    return () => { clearTimeout(timer); controller.abort() }
  }, [view, kind, selected, query, from, to, page, retry])
  function openRoute(route: Route) {
    if (window.location.pathname !== paths[route]) window.history.pushState(null, '', paths[route])
    setView(route)
    setFilterOpen(false)
    if (route === 'schedule') {
      setError('')
      setLoading(true)
      setRetry(value => value + 1)
    }
    requestAnimationFrame(() => {
      if (routeFromLocation() !== route) return
      document.getElementById(route === 'schedule' ? 'schedule-heading' : 'schedule')?.focus()
    })
  }
  function followRoute(event: MouseEvent<HTMLAnchorElement>, route: Route) {
    // Let the browser handle modified clicks, middle-click and its native link menu.
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return
    event.preventDefault()
    openRoute(route)
  }
  function changeFilter(work: () => void) { work(); setPage(1); setLessons([]); setLoading(true); setError('') }
  function setPeriod(period: QuickPeriod, first: string, last: string) {
    setQuickPeriod(period)
    if (first !== from || last !== to || page !== 1) changeFilter(() => { setFrom(first); setTo(last) })
  }
  function choosePeriod(period: 'all' | 'today' | 'week') {
    let first = '', last = ''
    if (period !== 'all') {
      first = last = today
      if (period === 'week') {
        const monday = mondayOf(today)
        first = monday.toISOString().slice(0, 10)
        monday.setUTCDate(monday.getUTCDate() + 6)
        last = monday.toISOString().slice(0, 10)
      }
    }
    setPeriod(period, first, last)
  }
  const label = kind === 'groups' ? 'Группа' : kind === 'teachers' ? 'Преподаватель' : 'Аудитория'
  const filterFields = <div className="schedule-filters">
      <label>Смотреть по<select aria-label="Смотреть по" value={kind} onChange={e => { const next = e.target.value as typeof kind; if (next !== kind) changeFilter(() => { setKind(next); setOtherSelected([]); setGroups([]); setResourceSearch('') }) }}><option value="groups">Группам</option><option value="teachers">Преподавателям</option><option value="rooms">Аудиториям</option></select></label>
      <div className="resource-picker">
        <label>{label}<input type="search" aria-label={label} placeholder={`Введите ${kind === 'groups' ? 'название группы' : kind === 'teachers' ? 'ФИО преподавателя' : 'название аудитории'}`} value={resourceSearch} onChange={e => setResourceSearch(e.target.value)} /></label>
        {resourceSearch.trim() && <ul className="resource-suggestions" aria-label="Подсказки поиска">{groups.filter(n => !selected.includes(n) && n.toLocaleLowerCase('ru').includes(resourceSearch.trim().toLocaleLowerCase('ru'))).slice(0, 10).map(name => <li key={name}><button onClick={() => changeFilter(() => { setSelected(current => [...current, name]); setResourceSearch('') })}>Выбрать {name}</button></li>)}</ul>}
        {resourceSearch.trim() && !groups.some(n => !selected.includes(n) && n.toLocaleLowerCase('ru').includes(resourceSearch.trim().toLocaleLowerCase('ru'))) && <p role="status">Совпадений нет.</p>}
        <div className="selected-resources">{selected.map(name => <button key={name} aria-label={`Убрать ${name}`} onClick={() => changeFilter(() => setSelected(current => current.filter(n => n !== name)))}>{name} ×</button>)}</div>
        {selected.length ? <button onClick={() => changeFilter(() => { setSelected([]); setResourceSearch('') })}>Показать все</button> : <small>Показаны все. Начните вводить название для выбора.</small>}
      </div>
      <label className="schedule-query">Поиск в расписании<input type="search" placeholder="Группа, преподаватель, аудитория или предмет" value={query} onChange={e => changeFilter(() => setQuery(e.target.value))} /></label>
      <ScheduleDateRange today={today} from={from} to={to} onApply={(start, end) => {
        setPeriod(start ? 'custom' : 'all', start, end)
        if (compact) dismissFilters()
      }} />
      </div>
  return <div className={large ? 'app large' : 'app'}>
    <a className="skip" href="#schedule">Перейти к содержимому</a>
    <header className="site-header"><div className="header-inner"><div className="brand"><span className="brand-mark" aria-hidden="true">S<span>✳</span></span><span><strong>StudyFlow</strong><small>Расписание с ясностью</small></span></div><nav aria-label="Основная навигация"><a href={paths.schedule} aria-current={view === 'schedule' ? 'page' : undefined} onClick={event => followRoute(event, 'schedule')}>Расписание</a> {staff ? <>
      <a href={paths.planner} aria-current={view === 'planner' ? 'page' : undefined} onClick={event => followRoute(event, 'planner')}>Составитель</a>
      <a href={paths.catalog} aria-current={view === 'catalog' ? 'page' : undefined} onClick={event => followRoute(event, 'catalog')}>Справочники</a>
    </> : <a href={paths.student} aria-current={view !== 'schedule' ? 'page' : undefined} onClick={event => followRoute(event, 'student')}>{session ? 'Кабинет' : 'Войти'}</a>}</nav><button className="text-size" type="button" aria-pressed={large} onClick={() => setLarge(!large)}><span aria-hidden="true">Аа</span> Крупный текст</button></div></header>
    <main id="schedule" tabIndex={-1}>
      <div hidden={view === 'schedule'}>
        <CatalogPanel active={view !== 'schedule'} section={view === 'planner' ? 'planning' : view === 'student' ? 'student' : 'catalog'} session={session} restored={restored} sessionError={sessionError} setSession={changeSession} onOpenSchedule={group => { if (group) changeFilter(() => { setKind('groups'); setSavedGroups([group]); setResourceSearch(''); setQuery(''); setFrom(''); setTo(''); setQuickPeriod('all') }); openRoute('schedule') }} />
      </div>
      <div hidden={view !== 'schedule'}>
      <div className="page-intro"><div><p className="eyebrow"><span aria-hidden="true">✳</span> ВАШ УЧЕБНЫЙ ДЕНЬ</p><h1 id="schedule-heading" tabIndex={-1}>Расписание занятий<span className="title-dot">.</span></h1><p className="intro-copy">Всё, что нужно знать о занятиях, в одном месте. Найдите свою группу, преподавателя или аудиторию.</p></div><div className="intro-aside"><span className="intro-icon" aria-hidden="true">◷</span><span><strong>Время по Москве</strong><small>Расписание доступно без входа</small></span></div></div>
      {notice && <p role="note" className="source-notice">{notice}</p>}
      <div className="schedule-layout">{!compact && <aside className="filter-panel"><div className="filter-heading"><div><p className="section-kicker">НАСТРОЙТЕ ПРОСМОТР</p><h2>Найти занятия</h2></div><span aria-hidden="true">⌕</span></div><p className="filter-help">Выберите, чьё расписание показать, или воспользуйтесь поиском.</p>{filterFields}<div className="filter-footer"><span aria-hidden="true">✦</span> Можно выбрать несколько значений</div></aside>}<section className="schedule-results" aria-label="Результаты расписания"><div className="results-heading"><div><p className="section-kicker">ОПУБЛИКОВАННОЕ РАСПИСАНИЕ</p><h2>Ваши занятия</h2><p>{selected.length ? selected.join(' · ') : 'Выберите фильтры, чтобы найти нужные пары.'}</p></div><button className="refresh-button" aria-label="Обновить расписание" onClick={() => { setError(''); setLoading(true); setRetry(x => x + 1) }}><span aria-hidden="true">↻</span> <span className="refresh-label">Обновить расписание</span></button></div>
      <div className="quick-periods" role="group" aria-label="Период расписания">
        {([['today', 'Сегодня'], ['week', 'Неделя'], ['all', 'Все даты']] as const).map(([period, title]) =>
          <button key={period} type="button" aria-pressed={quickPeriod === period} onClick={() => choosePeriod(period)}>{title}</button>
        )}
      </div>
      {view === 'schedule' && <StudentCalendar today={today} from={from} to={to} compact={compact}
        before={<button ref={filterTrigger} type="button" className="student-filter-trigger" aria-haspopup="dialog"
          aria-expanded={filterOpen} aria-controls={filterOpen ? filterId : undefined} onClick={() => setFilterOpen(true)}>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
            <circle cx="10.5" cy="10.5" r="5.5"/><path d="m15 15 4 4"/>
          </svg>
          Поиск{(selected.length > 0 || query) && <i aria-hidden="true" />}
        </button>}
        onDay={day => setPeriod(day === today ? 'today' : 'day', day, day)} />}
      {compact && filterOpen && view === 'schedule' && <ScheduleSheet id={filterId} title="Поиск занятий" onDismiss={dismissFilters}>
        {filterFields}
        <button type="button" className="schedule-sheet__done" onClick={dismissFilters}>Показать занятия</button>
      </ScheduleSheet>}
      <div role="status" aria-live="polite">{loading ? 'Загружаем расписание…' : !error && !lessons.length ? (selected.length || query || from || to ? 'По выбранным условиям занятия не найдены. Попробуйте изменить фильтры.' : 'Занятия пока не опубликованы.') : ''}</div>
      {error && <div role="alert"><p>{error}</p><button onClick={() => { setLoading(true); setError(''); setLessons([]); setRetry(retry + 1) }}>Повторить</button></div>}
      <ul className="lessons">{lessons.map(lesson => <li key={lesson.id}>
        <div className="lesson-time"><span className="lesson-day">{lesson.day}</span><strong>{lesson.startsAt}–{lesson.endsAt}</strong></div><div className="lesson-content">
        <div className="lesson-tags">
          {lesson.kind && <span className="lesson-kind">Вид занятия: {lessonKindLabel(lesson.kind, lesson.subject)}</span>}
          {lesson.replacementStatus === 'cancelled'
            ? <strong className="lesson-cancelled">Занятие отменено по данным источника</strong>
            : lesson.isReplacement && <strong className="lesson-replacement">Замена</strong>}
        </div>
        <h3>{lesson.subject || 'Дисциплина не указана'}</h3><p className="lesson-meta"><strong>{lesson.room || 'Аудитория не указана'}</strong><span>{lesson.teacher || 'Преподаватель не указан'}</span></p>
        <p className="lesson-groups">{lesson.participants?.length ? lesson.participants.map(p => `${p.group}${p.subgroup ? ` · п/г ${p.subgroup}` : ''}`).join('; ') : lesson.group}</p>
        {(lesson.weekType || lesson.pairNumber) && <p>{[lesson.weekType, lesson.pairNumber ? `пара №${lesson.pairNumber}` : ''].filter(Boolean).join(' · ')}</p>}
      </div></li>)}</ul>
      {!loading && !error && <div className="toolbar"><p>Найдено занятий: {total} · страница {page} из {Math.max(1, Math.ceil(total / 50))}</p><button disabled={page === 1} onClick={() => { setLoading(true); setPage(p => p - 1) }}>Назад</button><button disabled={page * 50 >= total} onClick={() => { setLoading(true); setPage(p => p + 1) }}>Далее</button></div>}
      </section></div></div>
    </main>
  </div>
}
export default App
