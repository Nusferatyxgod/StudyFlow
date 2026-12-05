import CatalogSearchPicker from './CatalogSearchPicker'
import { useId, useMemo, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'
import type { Calendar, GeneratedDraft, Lesson } from './WorkloadCalculationPanel'
import './DraftDayEditor.css'

type Position = { date: string; startsAt: string; endsAt: string }
type Move = { lesson: Lesson; date: string; startsAt: string; version: number; undo?: boolean }
type Checked = { position: Position; conflicts: string[]; warnings: string[] }
type Saved = { lesson: Lesson; version: number; warnings: string[] }
const keyOf = (lesson: Lesson) => `${lesson.workloadId}:${lesson.number}`
const clock = (value: string) => value.slice(0, 5)
const minutes = (value: string) => Number(value.slice(0, 2)) * 60 + Number(value.slice(3, 5))
const asClock = (value: number) => `${String(Math.floor(value / 60)).padStart(2, '0')}:${String(value % 60).padStart(2, '0')}`
const today = () => new Date().toLocaleDateString('sv-SE', { timeZone: 'Europe/Moscow' })
const nextDay = (date: string, delta: number) => {
  const utc = new Date(`${date}T00:00:00Z`)
  utc.setUTCDate(utc.getUTCDate() + delta)
  return utc.toISOString().slice(0, 10)
}

export default function DraftDayEditor({ draft, calendar, data, session, unavailable, onSaved }: {
  draft: GeneratedDraft; calendar?: Calendar; data: Data; session: Session; unavailable: boolean
  onSaved: (saved: Saved) => void
}) {
  const labels = useId()
  const [pickedGroup, setGroup] = useState(0)
  const [pickedDate, setDate] = useState('')
  const [dragging, setDragging] = useState<Lesson | null>(null)
  const [move, setMove] = useState<Move | null>(null)
  const [checked, setChecked] = useState<Checked | null>(null)
  const [pending, setPending] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const [undo, setUndo] = useState<Move | null>(null)
  const request = useRef(false)
  const drag = useRef<Move | null>(null)
  const byGroup = useMemo(() => {
    const groups = new Map<number, Lesson[]>()
    for (const lesson of draft.lessons) for (const id of new Set(lesson.participants.map(p => p.groupId))) {
      const group = groups.get(id)
      if (group) group.push(lesson)
      else groups.set(id, [lesson])
    }
    return groups
  }, [draft.lessons])
  const groups = useMemo(() => {
    const names = new Map(data.groups.map(group => [group.id, group.name]))
    return [...byGroup.keys()].map(id => ({ id, name: names.get(id) ?? `Группа №${id}` })).sort((a, b) => a.name.localeCompare(b.name, 'ru', { numeric: true }))
  }, [byGroup, data.groups])
  const group = byGroup.has(pickedGroup) ? pickedGroup : groups[0]?.id
  const groupLessons = byGroup.get(group) ?? []
  const date = pickedDate || groupLessons.reduce((first, lesson) => !first || lesson.date < first ? lesson.date : first, '') || today()
  const day = groupLessons.filter(lesson => lesson.date === date).sort((a, b) => a.startsAt.localeCompare(b.startsAt))
  const weekday = new Date(`${date}T00:00:00Z`).getUTCDay() || 7
  const slots = [...new Set([...(calendar?.input.slots ?? []).filter(slot => slot.weekday === weekday).map(slot => clock(slot.startsAt)), ...day.map(lesson => clock(lesson.startsAt))])].sort()
  const disabled = pending || unavailable
  const stale = Boolean(move && move.version !== draft.version)
  const name = (lesson: Lesson) => data.subjects.find(subject => subject.id === lesson.subjectId)?.name ?? `Пара №${lesson.number}`

  function choose(candidate: Move) {
    setMove(candidate); setChecked(null); setError(''); setMessage('')
  }
  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!move || stale || disabled || request.current) return
    const { lesson, date, startsAt, version } = move
    const finish = minutes(startsAt) + minutes(lesson.endsAt) - minutes(lesson.startsAt)
    if (!date || !/^\d{2}:\d{2}$/.test(startsAt) || !Number.isFinite(finish) || finish >= 1440) {
      setError('Пара должна закончиться до полуночи. Выберите другое время.'); return
    }
    const position = { date, startsAt, endsAt: asClock(finish) }
    if (lesson.date === date && clock(lesson.startsAt) === startsAt) { setError('Это исходное время пары. Выберите другое.'); return }
    request.current = true; setPending(true); setError('')
    const path = `/api/planning/generated-drafts/${draft.id}/lessons/${lesson.workloadId}/${lesson.number}`
    const send = <T,>(flags: { checkOnly?: boolean; confirmConflicts?: boolean }) => api<T>(path, { method: 'PUT',
      body: JSON.stringify({ version, ...position, teacherId: lesson.teacherId, roomId: lesson.roomId, ...flags }),
    }, session.token)
    try {
      if (!checked) {
        const outcome = await send<Omit<Checked, 'position'>>({ checkOnly: true })
        setChecked({ position, ...outcome })
      } else {
        const saved = await send<Saved>({ confirmConflicts: checked.conflicts.length > 0 })
        onSaved(saved)
        setUndo(move.undo ? null : { lesson: saved.lesson, date: lesson.date, startsAt: clock(lesson.startsAt), version: saved.version, undo: true })
        setDate(saved.lesson.date)
        setMove(null); setChecked(null)
        setMessage([move.undo ? 'Перенос отменён.' : 'Пара перенесена в черновике.', 'Опубликованное расписание не изменилось.', ...saved.warnings].join(' '))
      }
    } catch (reason) { setError(errorMessage(reason)); setChecked(null) }
    finally { request.current = false; setPending(false) }
  }

  return <section className="draft-day" aria-labelledby={labels + '-heading'}>
    <h4 id={labels + '-heading'}>Ручной режим · день группы</h4>
    <p>Потяните пару за ≡ к нужному времени или нажмите «Перенести». Изменения видны только в черновике.</p>
    {!groups.length ? <p>В черновике нет активных пар для переноса.</p> : <>
      <div className="draft-day__fields">
        <CatalogSearchPicker id={labels + '-group'} label="Группа черновика" value={group || 0} options={groups}
          placeholder="Найди группу" disabled={disabled || !!move} required={false} clearable={false}
          onChange={id => { setGroup(id); setDate('') }} />
        <label>День черновика<input type="date" disabled={disabled || !!move} value={date} onChange={event => { if (event.currentTarget.value) setDate(event.currentTarget.value) }} /></label>
        <div className="actions">
          <button type="button" disabled={disabled || !!move} onClick={() => setDate(nextDay(date, -1))}>Предыдущий день</button>
          <button type="button" disabled={disabled || !!move} onClick={() => setDate(nextDay(date, 1))}>Следующий день</button>
        </div>
      </div>
      <ul className="draft-day__lessons">
        {day.map(lesson => <li key={keyOf(lesson)}>
          <div className="draft-day__pair">
            <button type="button" className="draft-day__grip" aria-label={`Перетащить: ${name(lesson)}`} draggable={!disabled && !move} disabled={disabled || !!move}
              onDragStart={event => {
                if (disabled || move) { event.preventDefault(); return }
                drag.current = { lesson, date, startsAt: clock(lesson.startsAt), version: draft.version }
                event.dataTransfer.setData('text/plain', keyOf(lesson)); event.dataTransfer.effectAllowed = 'move'; setDragging(lesson)
              }}
              onDragEnd={() => { drag.current = null; setDragging(null) }}
              onClick={() => choose({ lesson, date, startsAt: clock(lesson.startsAt), version: draft.version })}><span aria-hidden="true">≡</span></button>
            <div><strong>{name(lesson)}</strong><br />{clock(lesson.startsAt)}–{clock(lesson.endsAt)}{lesson.participants.length > 1 && ' · общая пара'}</div>
            <button type="button" disabled={disabled || !!move} onClick={() => choose({ lesson, date, startsAt: clock(lesson.startsAt), version: draft.version })}>Перенести</button>
          </div>
          {!!lesson.manualMoveWarnings?.length && <details className="draft-day__warning"><summary>Конфликт при ручном переносе</summary>
            <ul>{lesson.manualMoveWarnings.map(warning => <li key={warning}>{warning}</li>)}</ul>
          </details>}
        </li>)}
      </ul>
      {!day.length && <p>На этот день у группы нет пар.</p>}
      <div className="draft-day__targets" hidden={!dragging} aria-label="Время для переноса">
        {slots.filter(time => !dragging || time !== clock(dragging.startsAt)).map(time => {
          const end = minutes(time) + (dragging ? minutes(dragging.endsAt) - minutes(dragging.startsAt) : 0)
          const occupied = day.some(lesson => dragging && keyOf(lesson) !== keyOf(dragging) && minutes(lesson.startsAt) < end && minutes(time) < minutes(lesson.endsAt))
          return <div key={time} className={occupied ? 'draft-day__target draft-day__target--busy' : 'draft-day__target'}
            onDragOver={event => { if (drag.current && !disabled) { event.preventDefault(); event.dataTransfer.dropEffect = 'move' } }}
            onDrop={event => {
              event.preventDefault()
              if (drag.current && !disabled && event.dataTransfer.getData('text/plain') === keyOf(drag.current.lesson)) choose({ ...drag.current, date, startsAt: time })
              drag.current = null; setDragging(null)
            }}>{time} · {occupied ? 'есть пара группы' : 'у группы пусто'}</div>
        })}
        <div className="draft-day__target" onDragOver={event => {
          if (drag.current && !disabled) { event.preventDefault(); event.dataTransfer.dropEffect = 'move' }
        }} onDrop={event => {
          event.preventDefault()
          if (drag.current && !disabled && event.dataTransfer.getData('text/plain') === keyOf(drag.current.lesson)) choose(drag.current)
          drag.current = null; setDragging(null)
        }}>Другое время или дата</div>
      </div>
      {undo && undo.version === draft.version && !move && <button type="button" disabled={disabled} onClick={() => choose(undo)}>Отменить последний перенос</button>}
    </>}
    {move && <form className="draft-day__move" onSubmit={submit}>
      <strong>{move.undo ? 'Вернуть' : 'Перенести'}: {name(move.lesson)}</strong>
      {move.lesson.participants.length > 1 && <p>Это общая пара: время изменится сразу у всех её групп в черновике.</p>}
      <fieldset disabled={disabled || stale}>
        <div className="draft-day__fields">
          <label>Новая дата<input type="date" min="2000-01-01" max="2100-12-31" required value={move.date} onChange={event => { setMove({ ...move, date: event.currentTarget.value }); setChecked(null); setError('') }} /></label>
          <label>Новое время начала<input type="time" required value={move.startsAt} onChange={event => { setMove({ ...move, startsAt: event.currentTarget.value }); setChecked(null); setError('') }} /></label>
        </div>
        {checked && <div role="status">
          <p>Новое время: {checked.position.startsAt}–{checked.position.endsAt}. Длительность пары не меняется.</p>
          {!!checked.conflicts.length && <div className="draft-day__warning"><strong>Конфликт: можно оставить в черновике. Для публикации нужно отдельно подтвердить исключение.</strong><ul>{checked.conflicts.map(text => <li key={text}>{text}</li>)}</ul></div>}
          {!!checked.warnings.length && <p>{checked.warnings.join(' ')}</p>}
        </div>}
        <button type="submit">{pending ? 'Проверяю…' : !checked ? 'Проверить перенос' : checked.conflicts.length ? 'Всё равно перенести' : move.undo ? 'Вернуть пару' : 'Сохранить перенос'}</button>
      </fieldset>
      {stale && <p role="alert">Черновик изменился. Закройте форму и выберите пару заново.</p>}
      <button type="button" disabled={pending} onClick={() => { setMove(null); setChecked(null); setError('') }}>Не переносить</button>
    </form>}
    {message && <p role="status">{message}</p>}
    {error && <p role="alert">{error}</p>}
  </section>
}
