import { useEffect, useId, useRef, useState } from 'react'
import { mondayOf } from './academicWeek'
import './DatePicker.css'

const weekDays = ['Пн', 'Вт', 'Ср', 'Чт', 'Пт', 'Сб', 'Вс']
const monthName = new Intl.DateTimeFormat('ru-RU', { month: 'long', year: 'numeric', timeZone: 'UTC' })
const fullDayName = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric', weekday: 'long', timeZone: 'UTC' })
const shortDayName = new Intl.DateTimeFormat('ru-RU', { day: 'numeric', month: 'long', year: 'numeric', timeZone: 'UTC' })
const utcDate = (day: string) => new Date(day + 'T00:00:00Z')
const isoDay = (date: Date) => date.toISOString().slice(0, 10)
function shiftDate(day: string, days: number) {
  const date = utcDate(day)
  date.setUTCDate(date.getUTCDate() + days)
  return isoDay(date)
}


export function MonthCalendar({ today, month, from, to, onMonth, onDay, id, range, field, min, max }: {
  today: string; month: string; from: string; to: string; onMonth: (month: string) => void; onDay: (day: string) => void
  id?: string; range?: boolean; field?: boolean; min?: string; max?: string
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
  return <div id={id} className={range || field ? 'range-calendar__month' : 'student-calendar__month'} role="group"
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
      if (next && !next.disabled) { event.preventDefault(); next.focus() }
    }}>
      {weekDays.map(name => <span key={name} aria-hidden="true">{name}</span>)}
      {Array.from({ length: days }, (_, offset) => {
        const day = shiftDate(gridStart, offset)
        return <button key={day} type="button" aria-label={fullDayName.format(utcDate(day))} data-date={day} disabled={Boolean((min && day < min) || (max && day > max))}
          aria-pressed={range ? day === from || day === to : Boolean(from && from === to && day === from)}
          aria-current={day === today ? 'date' : undefined}
          data-range={Boolean(from && to && from !== to && (range ? from < day && day < to : from <= day && day <= to)) || undefined}
          data-other-month={!day.startsWith(month) || undefined} onClick={() => onDay(day)}>{Number(day.slice(8))}</button>
      })}
    </div>
  </div>
}


export default function DatePicker({ label, value, onChange, today, min, max, disabled, required }: {
  label: string; value: string; onChange: (value: string) => void; today: string
  min?: string; max?: string; disabled?: boolean; required?: boolean
}) {
  const [open, setOpen] = useState(false)
  const [month, setMonth] = useState((value || today).slice(0, 7))
  const id = useId()
  const ref = useRef<HTMLDialogElement>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    const dialog = ref.current
    if (!open || !dialog) return
    dialog.showModal()
    const active = dialog.querySelector<HTMLButtonElement>('[aria-pressed=true]:not(:disabled),[aria-current=date]:not(:disabled)')
    if (active) active.focus()
    return () => dialog.close()
  }, [open])
  function close() {
    setOpen(false)
    requestAnimationFrame(() => trigger.current?.focus())
  }
  return <div className="sf-date-field">
    <strong id={id + '-label'}>{label}</strong>
    <button type="button" ref={trigger} className="sf-date-trigger" aria-labelledby={id + '-label ' + id + '-value'}
      aria-expanded={open} aria-haspopup="dialog" disabled={disabled} onClick={() => {
        setMonth((value || today).slice(0, 7)); setOpen(true)
      }}>
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
        <rect x="3.5" y="5.5" width="17" height="15" rx="2.5"/><path d="M7.5 3.5v4m9-4v4m-13 3h17m-12 5h7"/>
      </svg>
      <span id={id + '-value'}>{value ? shortDayName.format(utcDate(value)) : 'Выбрать дату'}</span>
    </button>
    {open && <dialog ref={ref} className="sf-date-dialog" aria-label={label} onCancel={event => {
      event.preventDefault(); close()
    }} onClick={event => { if (event.target === event.currentTarget) close() }}>
      <div className="sf-date-dialog__body">
        <div className="sf-date-dialog__title"><strong>{label}</strong><button type="button" aria-label="Закрыть календарь" onClick={close}>×</button></div>
        <MonthCalendar today={today} from={value} to={value} month={month} onMonth={setMonth} min={min} max={max}
          onDay={day => { onChange(day); close() }} field />
        <small>{required ? 'Нажми на дату, чтобы выбрать срок.' : 'Нажми на нужную дату.'}</small>
      </div>
    </dialog>}
  </div>
}
