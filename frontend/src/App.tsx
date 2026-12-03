import { useEffect, useState, type MouseEvent } from 'react'
import './App.css'
import CatalogPanel from './CatalogPanel'
import { lessonKindLabel } from './lessonKind'
import { mondayOf } from './academicWeek'

type Route = 'schedule' | 'planner' | 'catalog'
const paths: Record<Route, string> = { schedule: '/schedule', planner: '/planner', catalog: '/catalog' }
function routeFromLocation(): Route {
  const path = window.location.pathname.replace(/\/+$/, '')
  return path === paths.planner ? 'planner' : path === paths.catalog ? 'catalog' : 'schedule'
}

type Lesson = { id: number; group: string; day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; participants?: { group: string; subgroup: number }[]; kind?: string; weekType?: string; pairNumber?: number; isReplacement?: boolean; replacementStatus?: string }
async function getJson<T>(url: string, signal: AbortSignal): Promise<T> {
  const response = await fetch(url, { signal })
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  return response.json() as Promise<T>
}
type QuickPeriod = 'all' | 'today' | 'week' | 'custom'
const savedGroupKey = 'studyflow.schedule.groups'
function readSavedGroups(): string[] {
  try {
    const stored: unknown = JSON.parse(localStorage.getItem(savedGroupKey) ?? '[]')
    return Array.isArray(stored) ? stored.filter((value): value is string => typeof value === 'string') : []
  } catch { return [] }
}

function App() {
  const [groups, setGroups] = useState<string[]>([])
  const [savedGroups, setSavedGroups] = useState(readSavedGroups)
  const [otherSelected, setOtherSelected] = useState<string[]>([])
  const [kind, setKind] = useState<'groups' | 'teachers' | 'rooms'>('groups')
  const selected = kind === 'groups' ? savedGroups : otherSelected
  const setSelected = kind === 'groups' ? setSavedGroups : setOtherSelected
  const [quickPeriod, setQuickPeriod] = useState<QuickPeriod>('all')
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
  const [view, setView] = useState(routeFromLocation)
  const [retry, setRetry] = useState(0)
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    try { localStorage.setItem(savedGroupKey, JSON.stringify(savedGroups)) } catch { /* browsing still works without storage */ }
  }, [savedGroups])
  useEffect(() => {
    function onPopState() {
      const route = routeFromLocation()
      setView(route)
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
    document.title = view === 'planner' ? 'Составитель · StudyFlow' : view === 'catalog' ? 'Справочники · StudyFlow' : 'Расписание · StudyFlow'
  }, [view])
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
  function choosePeriod(period: Exclude<QuickPeriod, 'custom'>) {
    let first = '', last = ''
    if (period !== 'all') {
      const parts = new Intl.DateTimeFormat('en', { timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(new Date())
      const today = ['year', 'month', 'day'].map(type => parts.find(part => part.type === type)?.value).join('-')
      first = last = today
      if (period === 'week') {
        const monday = mondayOf(today)
        first = monday.toISOString().slice(0, 10)
        monday.setUTCDate(monday.getUTCDate() + 6)
        last = monday.toISOString().slice(0, 10)
      }
    }
    setQuickPeriod(period)
    if (first !== from || last !== to || page !== 1) changeFilter(() => { setFrom(first); setTo(last) })
  }
  const label = kind === 'groups' ? 'Группа' : kind === 'teachers' ? 'Преподаватель' : 'Аудитория'
  return <div className={large ? 'app large' : 'app'}>
    <a className="skip" href="#schedule">Перейти к содержимому</a>
    <header className="site-header"><div className="header-inner"><div className="brand"><span className="brand-mark" aria-hidden="true">S<span>✳</span></span><span><strong>StudyFlow</strong><small>Расписание с ясностью</small></span></div><nav aria-label="Основная навигация"><a href={paths.schedule} aria-current={view === 'schedule' ? 'page' : undefined} onClick={event => followRoute(event, 'schedule')}>Расписание</a> <a href={paths.planner} aria-current={view === 'planner' ? 'page' : undefined} onClick={event => followRoute(event, 'planner')}>Составитель</a> <a href={paths.catalog} aria-current={view === 'catalog' ? 'page' : undefined} onClick={event => followRoute(event, 'catalog')}>Справочники и вход</a></nav><button className="text-size" type="button" aria-pressed={large} onClick={() => setLarge(!large)}><span aria-hidden="true">Аа</span> Крупный текст</button></div></header>
    <main id="schedule" tabIndex={-1}>
      <div hidden={view === 'schedule'}>
        <CatalogPanel active={view !== 'schedule'} section={view === 'planner' ? 'planning' : 'catalog'} onSectionChange={section => openRoute(section === 'planning' ? 'planner' : 'catalog')} onOpenSchedule={() => openRoute('schedule')} />
      </div>
      <div hidden={view !== 'schedule'}>
      <div className="page-intro"><div><p className="eyebrow"><span aria-hidden="true">✳</span> ВАШ УЧЕБНЫЙ ДЕНЬ</p><h1 id="schedule-heading" tabIndex={-1}>Расписание занятий<span className="title-dot">.</span></h1><p className="intro-copy">Всё, что нужно знать о занятиях, в одном месте. Найдите свою группу, преподавателя или аудиторию.</p></div><div className="intro-aside"><span className="intro-icon" aria-hidden="true">◷</span><span><strong>Время по Москве</strong><small>Расписание доступно без входа</small></span></div></div>
      {notice && <p role="note" className="source-notice">{notice}</p>}
      <div className="schedule-layout"><aside className="filter-panel"><div className="filter-heading"><div><p className="section-kicker">НАСТРОЙТЕ ПРОСМОТР</p><h2>Найти занятия</h2></div><span aria-hidden="true">⌕</span></div><p className="filter-help">Выберите, чьё расписание показать, или воспользуйтесь поиском.</p><div className="schedule-filters">
      <label>Смотреть по<select aria-label="Смотреть по" value={kind} onChange={e => { const next = e.target.value as typeof kind; if (next !== kind) changeFilter(() => { setKind(next); setOtherSelected([]); setGroups([]); setResourceSearch('') }) }}><option value="groups">Группам</option><option value="teachers">Преподавателям</option><option value="rooms">Аудиториям</option></select></label>
      <div className="resource-picker">
        <label>{label}<input type="search" aria-label={label} placeholder={`Введите ${kind === 'groups' ? 'название группы' : kind === 'teachers' ? 'ФИО преподавателя' : 'название аудитории'}`} value={resourceSearch} onChange={e => setResourceSearch(e.target.value)} /></label>
        {resourceSearch.trim() && <ul className="resource-suggestions" aria-label="Подсказки поиска">{groups.filter(n => !selected.includes(n) && n.toLocaleLowerCase('ru').includes(resourceSearch.trim().toLocaleLowerCase('ru'))).slice(0, 10).map(name => <li key={name}><button onClick={() => changeFilter(() => { setSelected(current => [...current, name]); setResourceSearch('') })}>Выбрать {name}</button></li>)}</ul>}
        {resourceSearch.trim() && !groups.some(n => !selected.includes(n) && n.toLocaleLowerCase('ru').includes(resourceSearch.trim().toLocaleLowerCase('ru'))) && <p role="status">Совпадений нет.</p>}
        <div className="selected-resources">{selected.map(name => <button key={name} aria-label={`Убрать ${name}`} onClick={() => changeFilter(() => setSelected(current => current.filter(n => n !== name)))}>{name} ×</button>)}</div>
        {selected.length ? <button onClick={() => changeFilter(() => { setSelected([]); setResourceSearch('') })}>Показать все</button> : <small>Показаны все. Начните вводить название для выбора.</small>}
      </div>
      <label className="schedule-query">Поиск в расписании<input type="search" placeholder="Группа, преподаватель, аудитория или предмет" value={query} onChange={e => changeFilter(() => setQuery(e.target.value))} /></label>
      <details><summary>Период</summary><div className="toolbar"><label>С даты<input type="date" value={from} onChange={e => changeFilter(() => { setQuickPeriod('custom'); setFrom(e.target.value) })} /></label><label>По дату<input type="date" value={to} min={from || undefined} onChange={e => changeFilter(() => { setQuickPeriod('custom'); setTo(e.target.value) })} /></label></div></details>
      </div><div className="filter-footer"><span aria-hidden="true">✦</span> Можно выбрать несколько значений</div></aside><section className="schedule-results" aria-label="Результаты расписания"><div className="results-heading"><div><p className="section-kicker">ОПУБЛИКОВАННОЕ РАСПИСАНИЕ</p><h2>Ваши занятия</h2><p>{selected.length ? selected.join(' · ') : 'Выберите фильтры, чтобы найти нужные пары.'}</p></div><button className="refresh-button" onClick={() => { setError(''); setLoading(true); setRetry(x => x + 1) }}><span aria-hidden="true">↻</span> Обновить расписание</button></div>
      <div className="quick-periods" role="group" aria-label="Период расписания">
        {([['today', 'Сегодня'], ['week', 'Неделя'], ['all', 'Все даты']] as const).map(([period, title]) =>
          <button key={period} type="button" aria-pressed={quickPeriod === period} onClick={() => choosePeriod(period)}>{title}</button>
        )}
      </div>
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
