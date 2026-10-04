import { useEffect, useState } from 'react'
import './App.css'
import CatalogPanel from './CatalogPanel'

type Lesson = { id: number; group: string; day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; participants?: { group: string; subgroup: number }[]; kind?: string; weekType?: string; pairNumber?: number; isReplacement?: boolean; replacementStatus?: string }
async function getJson<T>(url: string, signal: AbortSignal): Promise<T> {
  const response = await fetch(url, { signal })
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  return response.json() as Promise<T>
}
function App() {
  const [groups, setGroups] = useState<string[]>([])
  const [selected, setSelected] = useState<string[]>([])
  const [kind, setKind] = useState<'groups' | 'teachers' | 'rooms'>('groups')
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
  const [view, setView] = useState<'schedule' | 'catalog'>('schedule')
  const [retry, setRetry] = useState(0)
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    getJson<{ notice: string | null }>('/api/public/notice', controller.signal).then(data => setNotice(data.notice)).catch(() => { if (!controller.signal.aborted) setNotice('Сведения о проверке опубликованного расписания временно недоступны.') })
    return () => controller.abort()
  }, [retry])
  useEffect(() => {
    const controller = new AbortController()
    getJson<string[]>(`/api/public/resources?kind=${kind}`, controller.signal).then(setGroups)
      .catch(() => { if (!controller.signal.aborted) setError('Не удалось загрузить список для выбора.') })
    return () => controller.abort()
  }, [kind, retry])
  useEffect(() => {
    const controller = new AbortController()
    const timer = setTimeout(() => {
      const params = new URLSearchParams({ kind, q: query, from, to, page: String(page) })
      selected.forEach(name => params.append('resource', name))
      getJson<{ total: number; lessons: Lesson[] }>(`/api/public/search?${params}`, controller.signal).then(data => {
        setLessons(data.lessons); setTotal(data.total); setLoading(false)
      }).catch(() => { if (!controller.signal.aborted) { setError('Расписание временно недоступно. Проверьте даты и повторите.'); setLoading(false) } })
    }, 250)
    return () => { clearTimeout(timer); controller.abort() }
  }, [kind, selected, query, from, to, page, retry])
  function changeFilter(work: () => void) { work(); setPage(1); setLessons([]); setLoading(true); setError('') }
  const label = kind === 'groups' ? 'Группа' : kind === 'teachers' ? 'Преподаватель' : 'Аудитория'
  return <div className={large ? 'app large' : 'app'}>
    <a className="skip" href="#schedule">Перейти к содержимому</a>
    <header><strong>StudyFlow</strong><nav aria-label="Основная навигация"><button aria-pressed={view === 'schedule'} onClick={() => { setView('schedule'); setError(''); setLoading(true); setRetry(x => x + 1) }}>Расписание</button> <button aria-pressed={view === 'catalog'} onClick={() => setView('catalog')}>Справочники и вход</button></nav><button type="button" aria-pressed={large} onClick={() => setLarge(!large)}>Крупный текст</button></header>
    <main id="schedule" tabIndex={-1}>
      <div hidden={view !== 'catalog'}><CatalogPanel /></div>
      <div hidden={view !== 'schedule'}>
      <p className="eyebrow">Учебное расписание</p>
      <h1>Расписание</h1>
      <p>Учебный прототип. Время занятий — московское.</p>
      {notice && <p role="note" className="source-notice">{notice}</p>}
      <button onClick={() => { setError(''); setLoading(true); setRetry(x => x + 1) }}>Обновить расписание</button>
      <div className="schedule-filters">
      <label>Смотреть по<select aria-label="Смотреть по" value={kind} onChange={e => { const next = e.target.value as typeof kind; if (next !== kind) changeFilter(() => { setKind(next); setSelected([]); setGroups([]); setResourceSearch('') }) }}><option value="groups">Группам</option><option value="teachers">Преподавателям</option><option value="rooms">Аудиториям</option></select></label>
      <label htmlFor="group">{label}
      <select id="group" aria-label={label} value={selected.length > 1 ? '__multiple' : selected[0] ?? ''} onChange={event => changeFilter(() => setSelected(event.target.value ? [event.target.value] : []))}>
        <option value="">{kind === 'groups' ? 'Все группы' : kind === 'teachers' ? 'Все преподаватели' : 'Все аудитории'}</option>
        {selected.length > 1 && <option value="__multiple">Выбрано: {selected.length}</option>}
        {groups.map(name => <option key={name}>{name}</option>)}
      </select>
      </label>
      <details className="resource-picker"><summary>Выбрать несколько · {selected.length ? selected.length : 'все'}</summary>
        <label>Найти в списке<input value={resourceSearch} onChange={e => setResourceSearch(e.target.value)} /></label>
        <label className="check"><input type="checkbox" checked={!selected.length} onChange={() => changeFilter(() => setSelected([]))} />Все</label>
        <div className="resource-options">{groups.filter(n => n.toLocaleLowerCase('ru').includes(resourceSearch.toLocaleLowerCase('ru'))).map(name => <label className="check" key={name}><input type="checkbox" checked={selected.includes(name)} onChange={() => changeFilter(() => setSelected(current => current.includes(name) ? current.filter(n => n !== name) : [...current, name]))} />{name}</label>)}</div>
      </details>
      <label className="schedule-query">Поиск в расписании<input type="search" placeholder="Группа, преподаватель, аудитория или предмет" value={query} onChange={e => changeFilter(() => setQuery(e.target.value))} /></label>
      <details><summary>Период</summary><div className="toolbar"><label>С даты<input type="date" value={from} onChange={e => changeFilter(() => setFrom(e.target.value))} /></label><label>По дату<input type="date" value={to} min={from || undefined} onChange={e => changeFilter(() => setTo(e.target.value))} /></label></div></details>
      </div>
      <div role="status" aria-live="polite">{loading ? 'Загружаем расписание…' : !error && !lessons.length ? 'Занятия не опубликованы.' : ''}</div>
      {error && <div role="alert"><p>{error}</p><button onClick={() => { setLoading(true); setError(''); setLessons([]); setRetry(retry + 1) }}>Повторить</button></div>}
      <ul className="lessons">{lessons.map(lesson => <li key={lesson.id}>
        <p>{lesson.day} · {lesson.startsAt}–{lesson.endsAt}</p>
        {lesson.replacementStatus === 'cancelled' && <p><strong>Занятие отменено по данным источника</strong></p>}
        <h2>{lesson.subject || 'Дисциплина не указана'}</h2><p>{lesson.teacher || 'Преподаватель не указан'} · {lesson.room || 'Аудитория не указана'}</p>
        <p>{lesson.participants ? lesson.participants.map(p => `${p.group}${p.subgroup ? ` · п/г ${p.subgroup}` : ''}`).join('; ') : lesson.group}</p>
        {lesson.kind && <p>Вид занятия: {lesson.kind}</p>}
        {lesson.weekType && <p>{lesson.weekType}{lesson.pairNumber ? ` · пара №${lesson.pairNumber}` : ''}{lesson.isReplacement ? ' · замена' : ''}</p>}
      </li>)}</ul>
      {!loading && !error && <div className="toolbar"><p>Найдено занятий: {total} · страница {page} из {Math.max(1, Math.ceil(total / 50))}</p><button disabled={page === 1} onClick={() => { setLoading(true); setPage(p => p - 1) }}>Назад</button><button disabled={page * 50 >= total} onClick={() => { setLoading(true); setPage(p => p + 1) }}>Далее</button></div>}
      </div>
    </main>
  </div>
}
export default App
