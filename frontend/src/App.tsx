import { useEffect, useState } from 'react'
import './App.css'
import CatalogPanel from './CatalogPanel'

type Lesson = { id: number; day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; participants?: { group: string; subgroup: number }[]; kind?: string; weekType?: string; pairNumber?: number; isReplacement?: boolean; replacementStatus?: string }
async function getJson<T>(url: string, signal: AbortSignal): Promise<T> {
  const response = await fetch(url, { signal })
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  return response.json() as Promise<T>
}
function App() {
  const [groups, setGroups] = useState<string[]>([])
  const [group, setGroup] = useState('')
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
    getJson<string[]>('/api/public/groups', controller.signal).then(data => {
      setGroups(data); setGroup(data[0] ?? '')
      if (!data.length) { setLessons([]); setLoading(false) }
    }).catch(() => {
      if (!controller.signal.aborted) { setError('Не удалось загрузить группы. Попробуйте ещё раз.'); setLoading(false) }
    })
    return () => controller.abort()
  }, [retry])
  useEffect(() => {
    if (!group) return
    const controller = new AbortController()
    getJson<Lesson[]>(`/api/public/schedule?group=${encodeURIComponent(group)}`, controller.signal).then(data => {
      setLessons(data); setLoading(false)
    }).catch(() => {
      if (!controller.signal.aborted) { setError('Расписание временно недоступно. Попробуйте ещё раз.'); setLoading(false) }
    })
    return () => controller.abort()
  }, [group, retry])
  return <div className={large ? 'app large' : 'app'}>
    <a className="skip" href="#schedule">Перейти к содержимому</a>
    <header><strong>StudyFlow</strong><nav aria-label="Основная навигация"><button aria-pressed={view === 'schedule'} onClick={() => { setView('schedule'); setError(''); setLoading(true); setRetry(x => x + 1) }}>Расписание</button> <button aria-pressed={view === 'catalog'} onClick={() => setView('catalog')}>Справочники и вход</button></nav><button type="button" aria-pressed={large} onClick={() => setLarge(!large)}>Крупный текст</button></header>
    <main id="schedule" tabIndex={-1}>
      <div hidden={view !== 'catalog'}><CatalogPanel /></div>
      <div hidden={view !== 'schedule'}>
      <p className="eyebrow">Учебное расписание</p>
      <h1>Расписание группы</h1>
      <p>Учебный прототип. Время занятий — московское.</p>
      {notice && <p role="note" className="error">{notice}</p>}
      <button onClick={() => { setError(''); setLoading(true); setRetry(x => x + 1) }}>Обновить расписание</button>
      <label htmlFor="group">Группа</label>
      <select id="group" value={group} onChange={event => { setLoading(true); setError(''); setLessons([]); setGroup(event.target.value) }} disabled={!groups.length}>
        {!groups.length && <option value="">Нет доступных групп</option>}
        {groups.map(name => <option key={name}>{name}</option>)}
      </select>
      <div role="status" aria-live="polite">{loading ? 'Загружаем расписание…' : !error && !lessons.length ? 'Занятия не опубликованы.' : ''}</div>
      {error && <div role="alert"><p>{error}</p><button onClick={() => { setLoading(true); setError(''); setLessons([]); setRetry(retry + 1) }}>Повторить</button></div>}
      <ul className="lessons">{lessons.map(lesson => <li key={lesson.id}>
        <p>{lesson.day} · {lesson.startsAt}–{lesson.endsAt}</p>
        {lesson.replacementStatus === 'cancelled' && <p><strong>Занятие отменено по данным источника</strong></p>}
        <h2>{lesson.subject || 'Дисциплина не указана'}</h2><p>{lesson.teacher || 'Преподаватель не указан'} · {lesson.room || 'Аудитория не указана'}</p>
        {lesson.participants && <p>{lesson.participants.map(p => `${p.group}${p.subgroup ? ` · п/г ${p.subgroup}` : ''}`).join('; ')}</p>}
        {lesson.kind && <p>Вид занятия: {lesson.kind}</p>}
        {lesson.weekType && <p>{lesson.weekType}{lesson.pairNumber ? ` · пара №${lesson.pairNumber}` : ''}{lesson.isReplacement ? ' · замена' : ''}</p>}
      </li>)}</ul>
      </div>
    </main>
  </div>
}
export default App
