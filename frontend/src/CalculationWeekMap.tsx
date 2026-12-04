import { useEffect, useId, useRef, useState } from 'react'
import './CalculationWeekMap.css'

export type WeekMapGroup = { id: number; name: string; placed: number; remaining: number; unplaced?: number; hasIssue?: boolean }
export type WeekMapLesson = {
  key: string
  date: string
  startsAt: string
  endsAt: string
  subject: string
  teacher: string
  room: string
  kind?: string
  capacityUnchecked?: boolean
  source?: 'proposed' | 'existing'
}
export type WeekMapIssue = { key: string; subject: string; count: number; reason: string; weekStart?: string }
export type CalculationWeekMapProps = {
  groups: WeekMapGroup[]
  groupId: number
  onGroupChange: (id: number) => void
  lessons: WeekMapLesson[]
  issues: WeekMapIssue[]
  weekStarts?: string[]
  onWeekChange?: (weekStart: string) => void
  overlayStatus?: 'loading' | 'unavailable' | 'partial'
  faculties?: { id: string; name: string }[]
  facultyId?: string
  onFacultyChange?: (id: string) => void
}

const groupPageSize = 24
const weekdays = ['Понедельник', 'Вторник', 'Среда', 'Четверг', 'Пятница', 'Суббота', 'Воскресенье']
const shortWeekdays = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс']
const shortDate = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'short', timeZone: 'UTC' })
const monthTitle = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric', timeZone: 'UTC' })
const longDate = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' })
const isoDate = /^\d{4}-\d{2}-\d{2}$/

function parseDate(date: string) {
  if (!isoDate.test(date)) return null
  const value = new Date(`${date}T00:00:00Z`)
  return Number.isFinite(value.getTime()) && value.toISOString().slice(0, 10) === date ? value : null
}

function addDays(date: string, days: number) {
  const value = parseDate(date)
  if (!value) return date
  value.setUTCDate(value.getUTCDate() + days)
  return value.toISOString().slice(0, 10)
}

function weekStartFor(date: string) {
  const value = parseDate(date)
  return value ? addDays(date, -((value.getUTCDay() + 6) % 7)) : null
}

function weekLabel(monday: string) {
  const start = parseDate(monday)
  const end = parseDate(addDays(monday, 6))
  return start && end ? `${shortDate.format(start)} – ${longDate.format(end)}` : monday
}

function CalendarIcon() {
  return <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
    <rect x="3.5" y="5.5" width="17" height="15" rx="2.5"/><path d="M7.5 3.5v4m9-4v4m-13 3h17m-12 4h3m2 0h3m-8 3h3"/>
  </svg>
}

function Arrow({ right = false }: { right?: boolean }) {
  return <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d={right ? 'm9 6 6 6-6 6' : 'm15 6-6 6 6 6'}/>
  </svg>
}

function WeekCalendar({ weeks, selected, onSelect }: { weeks: string[]; selected: string; onSelect: (date: string) => void }) {
  const panelId = useId()
  const ref = useRef<HTMLDivElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const [browsingMonth, setBrowsingMonth] = useState('')
  const [open, setOpen] = useState(false)
  const firstMonth = weeks[0].slice(0, 7)
  const lastMonth = addDays(weeks[weeks.length - 1], 6).slice(0, 7)
  const month = browsingMonth && browsingMonth >= firstMonth && browsingMonth <= lastMonth ? browsingMonth : selected.slice(0, 7)
  const firstDay = parseDate(month + '-01')!
  const gridStart = weekStartFor(month + '-01')!
  const daysInMonth = new Date(Date.UTC(firstDay.getUTCFullYear(), firstDay.getUTCMonth() + 1, 0)).getUTCDate()
  const rows = Math.ceil(((firstDay.getUTCDay() + 6) % 7 + daysInMonth) / 7)
  const selectedIndex = weeks.indexOf(selected)

  useEffect(() => {
    if (!open) return
    const dismiss = (event: PointerEvent) => {
      if (event.target instanceof Node && !ref.current?.contains(event.target)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => document.removeEventListener('pointerdown', dismiss)
  }, [open])

  function moveMonth(amount: number) {
    const next = new Date(firstDay.getTime())
    next.setUTCMonth(next.getUTCMonth() + amount)
    setBrowsingMonth(next.toISOString().slice(0, 7))
  }

  return <div ref={ref} className="cwm-week-control" onKeyDown={event => {
    if (open && event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setOpen(false)
      trigger.current?.focus()
    }
  }}>
    <div className="cwm-week-control__bar">
      <button type="button" className="cwm-icon-button" aria-label="Предыдущая учебная неделя" disabled={selectedIndex <= 0}
        onClick={() => { onSelect(weeks[selectedIndex - 1]); setOpen(false) }}><Arrow /></button>
      <button type="button" className="cwm-week-trigger" ref={trigger} aria-expanded={open} aria-controls={open ? panelId : undefined}
        onClick={() => { if (!open) setBrowsingMonth(selected.slice(0, 7)); setOpen(!open) }}>
        <CalendarIcon /><span><small>Учебная неделя</small><strong>{weekLabel(selected)}</strong></span>
      </button>
      <button type="button" className="cwm-icon-button" aria-label="Следующая учебная неделя" disabled={selectedIndex === weeks.length - 1}
        onClick={() => { onSelect(weeks[selectedIndex + 1]); setOpen(false) }}><Arrow right /></button>
    </div>
    {open && <div id={panelId} className="cwm-calendar" role="group" aria-label="Календарь учебных недель">
      <div className="cwm-calendar__header">
        <button type="button" className="cwm-icon-button" aria-label="Предыдущий месяц" disabled={month === firstMonth} onClick={() => moveMonth(-1)}><Arrow /></button>
        <strong aria-live="polite">{monthTitle.format(firstDay)}</strong>
        <button type="button" className="cwm-icon-button" aria-label="Следующий месяц" disabled={month === lastMonth} onClick={() => moveMonth(1)}><Arrow right /></button>
      </div>
      <div className="cwm-calendar__days" aria-hidden="true">{shortWeekdays.map(day => <span key={day}>{day}</span>)}</div>
      {Array.from({ length: rows }, (_, row) => {
        const monday = addDays(gridStart, row * 7)
        return <button key={monday} type="button" className="cwm-calendar__week" aria-label={weekLabel(monday)}
          aria-pressed={monday === selected} disabled={!weeks.includes(monday)}
          onClick={() => { onSelect(monday); setOpen(false); trigger.current?.focus() }}>
          {shortWeekdays.map((day, index) => {
            const date = addDays(monday, index)
            return <span key={day} aria-hidden="true" className={date.startsWith(month) ? undefined : 'cwm-calendar__outside'}>{Number(date.slice(8))}</span>
          })}
        </button>
      })}
      <p>Выберите строку, чтобы открыть неделю расчёта.</p>
    </div>}
  </div>
}

function normalizeGroupName(value: string) {
  return value.toLocaleLowerCase('ru').replace(/[\s\p{Pd}]+/gu, '')
}

function timeLabel(value: string) {
  return /^\d{2}:\d{2}/.test(value) ? value.slice(0, 5) : value
}

const failedCount = (group: WeekMapGroup) => group.unplaced ?? group.remaining
const hasProblems = (group: WeekMapGroup) => Boolean(group.hasIssue || failedCount(group) > 0)
const lessonStatus = (lesson: WeekMapLesson) => lesson.source === 'existing' ? 'Уже в расписании' : 'Предложено'

function LessonCard({ lesson, selected, inspectorId, onSelect }: {
  lesson: WeekMapLesson; selected: boolean; inspectorId: string; onSelect: () => void
}) {
  const start = timeLabel(lesson.startsAt), end = timeLabel(lesson.endsAt)
  return <button type="button" className={`cwm-lesson cwm-lesson--${lesson.source ?? 'proposed'}`}
    aria-pressed={selected} aria-controls={inspectorId} onClick={onSelect}>
    <span className="cwm-lesson__time"><time dateTime={start}>{start}</time>–<time dateTime={end}>{end}</time></span>
    <strong title={lesson.subject}>{lesson.subject}</strong>
    <span className="cwm-lesson__room" title={lesson.room || undefined}>{lesson.room || 'Аудитория не указана'}</span>
    {lesson.capacityUnchecked && <span className="cwm-lesson__warning">Вместимость не проверена</span>}
  </button>
}

export default function CalculationWeekMap({
  groups, groupId, onGroupChange, lessons, issues, weekStarts, onWeekChange, overlayStatus, faculties, facultyId, onFacultyChange,
}: CalculationWeekMapProps) {
  const titleId = useId()
  const inspectorId = useId()
  const inspectorRef = useRef<HTMLElement | null>(null)
  const searchRef = useRef<HTMLInputElement>(null)
  const [pickedLesson, setPickedLesson] = useState<{ key: string; group: number; week: string } | null>(null)
  const [onlyProblems, setOnlyProblems] = useState(false)
  const [groupQuery, setGroupQuery] = useState('')
  const [groupPage, setGroupPage] = useState<{ groupId: number; page: number } | null>(null)
  const [chosenWeek, setChosenWeek] = useState('')
  const [mobileDay, setMobileDay] = useState(0)
  const weeks = [...new Set([
    ...(weekStarts ?? []), ...lessons.filter(lesson => lesson.source !== 'existing').map(lesson => lesson.date), ...issues.flatMap(issue => issue.weekStart ? [issue.weekStart] : []),
  ].map(weekStartFor).filter((value): value is string => value !== null))].sort()
  const selectedWeek = weeks.includes(chosenWeek) ? chosenWeek : (weeks[0] ?? '')
  const notifiedWeek = useRef('')
  useEffect(() => {
    if (onWeekChange && selectedWeek && notifiedWeek.current !== selectedWeek) {
      notifiedWeek.current = selectedWeek
      onWeekChange(selectedWeek)
    }
  }, [onWeekChange, selectedWeek])

  const visibleGroups = onlyProblems ? groups.filter(hasProblems) : groups
  const query = normalizeGroupName(groupQuery)
  const matchingGroups = query ? visibleGroups.filter(group => normalizeGroupName(group.name).includes(query)) : visibleGroups
  const groupPages = Math.ceil(matchingGroups.length / groupPageSize)
  const selectedGroupPage = Math.max(0, Math.floor(matchingGroups.findIndex(group => group.id === groupId) / groupPageSize))
  const currentGroupPage = Math.min(groupPage?.groupId === groupId ? groupPage.page : selectedGroupPage, Math.max(0, groupPages - 1))
  const groupCards = matchingGroups.slice(currentGroupPage * groupPageSize, (currentGroupPage + 1) * groupPageSize)
  const selectedGroup = groups.find(group => group.id === groupId)
  const showSchedule = Boolean(selectedGroup && visibleGroups.some(group => group.id === groupId))
  const weekdayDates = selectedWeek ? weekdays.map((_day, index) => addDays(selectedWeek, index)) : []
  const weekIssues = issues.filter(issue => issue.weekStart && weekStartFor(issue.weekStart) === selectedWeek)
  const overallIssues = issues.filter(issue => !issue.weekStart || !weekStartFor(issue.weekStart))
  const issuesVisible = [...weekIssues, ...overallIssues]
  const hasKnownExisting = lessons.some(lesson => lesson.source === 'existing')
  const selectedLesson = pickedLesson?.group === groupId && pickedLesson.week === selectedWeek ?
    lessons.find(lesson => lesson.key === pickedLesson.key && weekdayDates.includes(lesson.date)) : undefined
  function selectLesson(lesson: WeekMapLesson) {
    setPickedLesson({ key: lesson.key, group: groupId, week: selectedWeek })
    if (window.matchMedia('(max-width: 62rem)').matches) {
      requestAnimationFrame(() => inspectorRef.current?.focus())
    }
  }

  function toggleProblems(enabled: boolean) {
    setOnlyProblems(enabled)
    setGroupPage(null)
    if (enabled && !groups.some(group => group.id === groupId && hasProblems(group))) {
      const firstProblem = groups.find(group => hasProblems(group) && normalizeGroupName(group.name).includes(query))
        ?? groups.find(hasProblems)
      if (firstProblem) onGroupChange(firstProblem.id)
    }
  }

  function issuesList(items: WeekMapIssue[]) {
    return items.map(issue => <details key={issue.key} className="cwm-issue">
      <summary><strong>{issue.subject}</strong><span>Не размещено: {issue.count}</span></summary>
      <p>{issue.reason || 'Подробная причина не указана в результате расчёта.'}</p>
    </details>)
  }

  return <section className="cwm" aria-labelledby={titleId}>
    <header className="cwm-header">
      <div>
        <p className="cwm-kicker">Результат расчёта</p>
        <h3 id={titleId}>Карта недели</h3>
        <p className="cwm-muted">Выберите группу и откройте занятие или причину, по которой его не удалось разместить.</p>
      </div>
    </header>
    <div className="cwm-workspace">
    <aside className="cwm-sidebar" aria-label="Группы и фильтры">
      <h4>Группы</h4>
      <div className="cwm-filters">
        {faculties && faculties.length > 0 && onFacultyChange && <label>
          Факультет
          <select value={facultyId ?? ''} onChange={event => onFacultyChange(event.currentTarget.value)}>
            <option value="">Все факультеты</option>
            {faculties.map(faculty => <option key={faculty.id} value={faculty.id}>{faculty.name}</option>)}
          </select>
        </label>}
        <div className="cwm-search" role="search" aria-label="Поиск групп расчёта">
          <div className="cwm-search__field">
            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true"><circle cx="10.5" cy="10.5" r="5.5"/><path d="m15 15 4 4"/></svg>
            <input ref={searchRef} type="search" aria-label="Найти группу" placeholder="Поиск группы" value={groupQuery}
              onChange={event => { setGroupQuery(event.currentTarget.value); setGroupPage({ groupId, page: 0 }) }}
              onKeyDown={event => { if (event.key === 'Escape' && groupQuery) {
                event.preventDefault()
                setGroupQuery('')
                setGroupPage(null)
              } }} />
            {groupQuery && <button type="button" aria-label="Очистить поиск группы" onClick={() => {
              setGroupQuery(''); setGroupPage(null); searchRef.current?.focus()
            }}>×</button>}
          </div>
          {query && matchingGroups.length > 0 && <span className="cwm-search__count" role="status">Найдено: {matchingGroups.length}</span>}
        </div>
        <label className="cwm-toggle">
          <input type="checkbox" checked={onlyProblems} onChange={event => toggleProblems(event.currentTarget.checked)} />
          Только группы с проблемами
        </label>
      </div>

    {groupCards.length > 0 ? <div className="cwm-groups" role="group" aria-label="Группы в расчёте">
      {groupCards.map(group => <button
        type="button"
        key={group.id}
        className="cwm-group"
        aria-pressed={group.id === groupId}
        onClick={() => onGroupChange(group.id)}
      >
        <strong>{group.name}</strong>
        <span className="cwm-group__count">Предложено: {group.placed}</span>
        {failedCount(group) > 0
          ? <span className="cwm-group__issue">Не размещено: {failedCount(group)}</span>
          : group.hasIssue
            ? <span className="cwm-group__issue">Есть предупреждения</span>
            : <span className="cwm-group__ready">Без замечаний в расчёте</span>}
      </button>)}
    </div> : <p className="cwm-empty" role="status">{query ? 'По этому запросу группы не найдены.' : onlyProblems ? 'Нет групп с проблемами по данным расчёта.' : 'В этом расчёте нет данных по группам.'}</p>}
    {groupPages > 1 && <nav className="cwm-group-pages" aria-label="Страницы списка групп">
      <button type="button" disabled={currentGroupPage === 0} onClick={() => setGroupPage({ groupId, page: currentGroupPage - 1 })}>Предыдущие группы</button>
      <span role="status">Страница {currentGroupPage + 1} из {groupPages} · найдено {matchingGroups.length}</span>
      <button type="button" disabled={currentGroupPage + 1 >= groupPages} onClick={() => setGroupPage({ groupId, page: currentGroupPage + 1 })}>Следующие группы</button>
    </nav>}
    </aside>

    {showSchedule && selectedGroup && <div className="cwm-body">
      <div className="cwm-toolbar">
        <div>
          <h4>{selectedGroup.name}</h4>
          {hasKnownExisting && <p className="cwm-legend"><span>Предложено</span><span>Уже в расписании</span></p>}
        </div>
        {selectedWeek && <WeekCalendar weeks={weeks} selected={selectedWeek} onSelect={setChosenWeek} />}
      </div>
      {overlayStatus && <p className="cwm-overlay" role="status">{
        { loading: 'Загружаем опубликованные занятия…', unavailable: 'Опубликованные занятия недоступны. На карте только предложения расчёта.',
          partial: 'Загружена только часть опубликованных занятий.' }[overlayStatus]
      }</p>}
      {weekdayDates.length > 0 && <>
        <div className="cwm-mobile-days" role="group" aria-label="День недели">
          {weekdayDates.map((date, index) => <button
            type="button"
            key={date}
            aria-pressed={mobileDay === index}
            aria-label={`${weekdays[index]}, ${shortDate.format(parseDate(date) ?? new Date(0))}`}
            onClick={() => setMobileDay(index)}
          >{shortWeekdays[index]}</button>)}
        </div>
        <div className="cwm-grid">
          {weekdayDates.map((date, index) => {
            const day = parseDate(date)
            const dayLessons = lessons.filter(lesson => lesson.date === date).sort((a, b) => a.startsAt.localeCompare(b.startsAt) || a.endsAt.localeCompare(b.endsAt))
            return <section key={date} className={`cwm-day${mobileDay === index ? ' cwm-day--active' : ''}`} aria-label={weekdays[index]}>
              <h5><span className="cwm-day__short">{shortWeekdays[index]}</span><span className="cwm-day__long">{weekdays[index]}</span>
                {day && <time dateTime={date}>{shortDate.format(day)}</time>}
              </h5>
              {dayLessons.length
                ? dayLessons.map(lesson => <LessonCard key={lesson.key} lesson={lesson} selected={selectedLesson?.key === lesson.key} inspectorId={inspectorId} onSelect={() => selectLesson(lesson)} />)
                : <p className="cwm-day__empty">Нет занятий в данных расчёта</p>}
            </section>
          })}
        </div>
        <p className="cwm-muted cwm-footnote">Пустой день на карте не означает, что группа, преподаватель или аудитория свободны.</p>
      </>}
      {weekdayDates.length === 0 && <p className="cwm-empty">В результате нет дат для карты недели.</p>}

    </div>}
    {showSchedule && <aside id={inspectorId} ref={inspectorRef} tabIndex={-1} className="cwm-inspector" aria-label="Детали пары">
      <h4>Детали пары</h4>
      {selectedLesson ? <>
        <p className="cwm-inspector__status">{lessonStatus(selectedLesson)}</p>
        <p className="cwm-inspector__subject">{selectedLesson.subject}</p>
        <dl className="cwm-lesson__details">
          <dt>Когда</dt><dd>{shortDate.format(parseDate(selectedLesson.date)!)} · {timeLabel(selectedLesson.startsAt)}–{timeLabel(selectedLesson.endsAt)}</dd>
          <dt>Преподаватель</dt><dd>{selectedLesson.teacher || 'Не указан'}</dd>
          <dt>Аудитория</dt><dd>{selectedLesson.room || 'Не указана'}</dd>
          {selectedLesson.kind && <><dt>Вид занятия</dt><dd>{selectedLesson.kind}</dd></>}
        </dl>
        {selectedLesson.capacityUnchecked && <p className="cwm-lesson__warning">Вместимость не проверена</p>}
        {selectedLesson.source !== 'existing' && <p className="cwm-muted">Чтобы перенести пару, сохраните результат и откройте день группы в черновике.</p>}
      </> : <p className="cwm-muted">Нажмите на пару в календаре, чтобы увидеть преподавателя, аудиторию и время.</p>}
      {issuesVisible.length > 0 && <section aria-label="Неразмещённые занятия" className="cwm-issues">
        <h4>Не удалось разместить</h4>
        {weekIssues.length > 0 && issuesList(weekIssues)}
        {overallIssues.length > 0 && <>
          <p className="cwm-muted">На весь период, без привязки к конкретной неделе</p>
          {issuesList(overallIssues)}
        </>}
      </section>}
    </aside>}
    </div>
  </section>
}
