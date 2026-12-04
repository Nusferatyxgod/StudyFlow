import { useEffect, useId, useRef, useState } from 'react'
import { api, errorMessage } from './api'
import DeadlineRadar, { addDays, type RadarActions } from './DeadlineRadar'
import { GroupHomework } from './TeacherHomework'
import './StudentProfile.css'

type StudentProfileProps = {
  displayName: string
  login: string
  token: string
  onOpenSchedule: (group?: string) => void
}
type ScheduleLesson = {
  id: number; group: string; date: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string
  replacementStatus?: string; isReplacement?: boolean
}
const preferences = '/api/auth/student-preferences'
const shortDay = new Intl.DateTimeFormat('ru-RU', { weekday: 'long', month: 'long', day: 'numeric', timeZone: 'UTC' })
function moscowClock() {
  const parts = new Intl.DateTimeFormat('en-GB', {
    timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  }).formatToParts(new Date())
  const get = (type: string) => parts.find(part => part.type === type)?.value ?? ''
  return { today: [get('year'), get('month'), get('day')].join('-'), time: [get('hour'), get('minute')].join(':') }
}
const normalize = (value: string) => value.toLocaleLowerCase('ru').replace(/[\s-]+/g, '')
export default function StudentProfile({ displayName, login, token, onOpenSchedule }: StudentProfileProps) {
  const titleId = useId()
  const pickerId = useId()
  const radar = useRef<RadarActions>(null)
  const { today, time } = moscowClock()
  const [group, setGroup] = useState<string | null>(null)
  const [groups, setGroups] = useState<string[]>([])
  const [query, setQuery] = useState('')
  const [editing, setEditing] = useState(false)
  const [saving, setSaving] = useState(false)
  const [groupError, setGroupError] = useState('')
  const [prefReady, setPrefReady] = useState(false)
  const [groupsError, setGroupsError] = useState('')
  const [lessonsError, setLessonsError] = useState('')
  const [result, setResult] = useState<{ group: string; lessons: ScheduleLesson[]; total: number } | null>(null)
  const [dayOffset, setDayOffset] = useState<0 | 1>(0)
  const [retry, setRetry] = useState(0)
  useEffect(() => {
    const controller = new AbortController()
    api<{ group: string | null }>(preferences, { cache: 'no-store', signal: controller.signal }, token)
      .then(data => { if (!controller.signal.aborted) { setGroup(data.group); setGroupError('') } })
      .catch(e => { if (!controller.signal.aborted) setGroupError(errorMessage(e)) })
      .finally(() => { if (!controller.signal.aborted) setPrefReady(true) })
    return () => controller.abort()
  }, [retry, token])
  useEffect(() => {
    const controller = new AbortController()
    api<string[]>('/api/public/resources?kind=groups', { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) { setGroups(data); setGroupsError('') } })
      .catch(() => { if (!controller.signal.aborted) setGroupsError('Список групп пока недоступен.') })
    return () => controller.abort()
  }, [retry])
  useEffect(() => {
    if (!group) return
    const controller = new AbortController()
    const params = new URLSearchParams({ kind: 'groups', resource: group, from: today, to: addDays(today, 7) })
    api<{ lessons: ScheduleLesson[]; total: number }>('/api/public/search?' + params, { signal: controller.signal })
      .then(data => { if (!controller.signal.aborted) { setResult({ group, lessons: data.lessons, total: data.total }); setLessonsError('') } })
      .catch(() => { if (!controller.signal.aborted) setLessonsError('Не удалось загрузить ближайшие занятия.') })
    return () => controller.abort()
  }, [group, today, retry])

  const suggestions = groups.filter(name => normalize(name).includes(normalize(query))).slice(0, 7)
  const ordered = result?.group === group ? [...result.lessons].sort((a, b) =>
    a.date.localeCompare(b.date) || a.startsAt.localeCompare(b.startsAt) || a.id - b.id) : []
  const next = ordered.find(row => row.replacementStatus !== 'cancelled'
    && (row.date > today || (row.date === today && row.endsAt > time)))
  const selectedDay = addDays(today, dayOffset)
  const agenda = ordered.filter(row => row.date === selectedDay)
  const maybeTruncated = result?.group === group && result.total > ordered.length &&
    ordered[ordered.length - 1]?.date <= selectedDay
  async function chooseGroup(value: string) {
    setSaving(true); setGroupError('')
    try {
      const saved = await api<{ group: string }>(preferences, { method: 'PUT', body: JSON.stringify({ group: value }) }, token)
      setGroup(saved.group); setEditing(false); setQuery(''); setLessonsError('')
    } catch (e) { setGroupError(errorMessage(e)) }
    finally { setSaving(false) }
  }

  return <section className="student-profile" aria-labelledby={titleId}>
    <header className="student-profile__intro">
      <div><p className="student-profile__eyebrow">СЕГОДНЯ · {shortDay.format(new Date(today + 'T00:00:00Z'))}</p>
        <h2 id={titleId}>Привет, {displayName}!</h2><p>{group ? 'Группа ' + group : 'Выберите группу для быстрого просмотра пар'}</p></div>
      <span className="student-profile__role">Студент</span>
    </header>
    <div className="student-profile__body">
      <section className="student-pane" aria-labelledby="student-lesson-title">
        <div className="student-pane__heading">
          <div><p className="student-pane__kicker">РАСПИСАНИЕ</p><h3 id="student-lesson-title">Ближайшая пара</h3></div>
          {group && <button type="button" onClick={() => setEditing(!editing)} aria-expanded={editing}>{editing ? 'Скрыть' : group + ' ▾'}</button>}
        </div>
        {!prefReady && <p role="status">Загружаем группу…</p>}
        {groupError && <div role="alert"><p>{groupError}</p><button type="button" onClick={() => setRetry(i => i + 1)}>Повторить</button></div>}
        {prefReady && (!group || editing) && <div className="student-group-picker">
          <label htmlFor={pickerId}>Моя группа</label>
          <input id={pickerId} type="search" value={query} placeholder="Например, ВИС31" onChange={e => setQuery(e.target.value)} />
          {groupsError ? <p role="alert">{groupsError} <button type="button" onClick={() => setRetry(i => i + 1)}>Повторить</button></p>
            : <ul>{suggestions.map(name => <li key={name}><button type="button" disabled={saving} onClick={() => void chooseGroup(name)}>{name}</button></li>)}</ul>}
          {!suggestions.length && query && !groupsError && <p>Совпадений нет.</p>}
        </div>}
        {group && (lessonsError ? <div role="alert"><p>{lessonsError}</p><button type="button" onClick={() => setRetry(i => i + 1)}>Повторить</button></div>
          : result?.group !== group ? <p role="status">Ищем ближайшую пару…</p>
          : next ? <div className="student-next">
            <p className="student-next__time">{next.date === today ? 'Сегодня' : shortDay.format(new Date(next.date + 'T00:00:00Z'))} · {next.startsAt}–{next.endsAt} МСК</p>
            <strong>{next.subject || 'Дисциплина не указана'}</strong>
            <p>{[next.room && 'Ауд. ' + next.room, next.teacher].filter(Boolean).join(' · ') || 'Аудитория и преподаватель не указаны'}</p>
            {next.isReplacement && <span className="lesson-replacement">Замена</span>}
            {next.subject.trim() && <button className="student-add-deadline" type="button"
              onClick={() => radar.current?.addFromLesson(next.subject)}>+ Добавить дедлайн</button>}
          </div> : <p className="student-empty">Ближайших пар на неделю нет в опубликованном расписании.</p>)}
        {group && !lessonsError && result?.group === group && <details className="student-day-agenda">
          <summary>Пары на день</summary>
          <div className="student-day-agenda__tabs" role="group" aria-label="День расписания">
            <button type="button" aria-pressed={dayOffset === 0} onClick={() => setDayOffset(0)}>Сегодня</button>
            <button type="button" aria-pressed={dayOffset === 1} onClick={() => setDayOffset(1)}>Завтра</button>
          </div>
          <p className="student-day-agenda__date" aria-live="polite">{shortDay.format(new Date(selectedDay + 'T00:00:00Z'))} · МСК</p>
          {!agenda.length && !maybeTruncated && <p className="student-empty">На этот день пары не опубликованы.</p>}
          <ul>{agenda.map(row => <li key={row.id}>
            <span className="student-day-agenda__time">{row.startsAt}–{row.endsAt}</span>
            <div className="student-day-agenda__info"><strong>{row.subject || 'Дисциплина не указана'}</strong>
              <span>{[row.room && 'Ауд. ' + row.room, row.teacher].filter(Boolean).join(' · ') || 'Данные об аудитории и преподавателе не указаны'}</span>
              {row.replacementStatus === 'cancelled' ? <span className="lesson-cancelled">Отменено</span>
                : row.isReplacement && <span className="lesson-replacement">Замена</span>}
            </div>
            {row.replacementStatus !== 'cancelled' && row.subject.trim() && <button type="button" className="student-agenda-task"
              aria-label={'Добавить дедлайн: ' + row.subject} onClick={() => radar.current?.addFromLesson(row.subject)}>+ Задача</button>}
          </li>)}</ul>
          {maybeTruncated && <p className="student-empty">Для полного списка откройте расписание.</p>}
        </details>}
        <button type="button" className="student-schedule-link" onClick={() => onOpenSchedule(group ?? undefined)}>Открыть расписание</button>
      </section>
      <DeadlineRadar ref={radar} token={token} today={today} />
      {group && <GroupHomework key={group} token={token} group={group} />}
    </div>
    <p className="student-profile__account">Ваш логин: <strong>{login}</strong></p>
  </section>
}
