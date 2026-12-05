import PublishedCorrectionPanel, { type PublishedCorrectionHandle } from './PublishedCorrectionPanel'
import { useCallback, useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'
import ImportPanel from './ImportPanel'
import WorkloadPanel from './WorkloadPanel'
import UnavailabilityPanel from './UnavailabilityPanel'
import CalendarPanel from './CalendarPanel'
import WorkloadCalculationPanel from './WorkloadCalculationPanel'
import CatalogSearchPicker from './CatalogSearchPicker'
import PlannerStatusBar, { type PlannerStatus } from './PlannerStatusBar'
import SuggestionSlotPicker, { standardPairs } from './SuggestionSlotPicker'
type Input = { groupId: number; teacherId: number; subjectId: number; roomId: number; date: string; startsAt: string; endsAt: string; equipmentIds: number[] }
type Lesson = { id: number; input: Input }
type Publication = { revision: number; delivered: boolean; createdAt: string }
type Suggestions = { options: Input[]; warnings: string[]; qualifiedTeachers: number; eligibleRooms: number; notice: string }
const blank = (): Input => ({ groupId: 0, teacherId: 0, subjectId: 0, roomId: 0, date: '', startsAt: '09:00', endsAt: '10:30', equipmentIds: [] })
export default function PlanningPanel({ session, data, loadingCatalog, onCatalogApplied }: { session: Session; data: Data; loadingCatalog: boolean; onCatalogApplied: () => void }) {
  const [lessons, setLessons] = useState<Lesson[]>([])
  const [publications, setPublications] = useState<Publication[]>([])
  const [input, setInput] = useState<Input>(blank)
  const [editing, setEditing] = useState<number | null>(null)
  const [deleting, setDeleting] = useState<number | null>(null)
  const [confirmPublish, setConfirmPublish] = useState(false)
  const [publicRevision, setPublicRevision] = useState<number | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [validationWarnings, setValidationWarnings] = useState<string[]>([])
  const [refresh, setRefresh] = useState(0)
  const [availabilityRevision, setAvailabilityRevision] = useState(0)
  const [draftRevision, setDraftRevision] = useState(0)
  const [workloadRevision, setWorkloadRevision] = useState(0)
  const [intervals, setIntervals] = useState(() => standardPairs.slice(0, 2).join(', '))
  const [suggestions, setSuggestions] = useState<Suggestions | null>(null)
  const [plannerStatus, setPlannerStatus] = useState<(PlannerStatus & { source: 'manual' | 'published' }) | null>(null)
  const correction = useRef<PublishedCorrectionHandle>(null)
  const reportCorrection = useCallback((status: PlannerStatus | null) => {
    setPlannerStatus(current => status ? { ...status, source: 'published' } : current?.source === 'published' ? null : current)
  }, [])
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const status: PlannerStatus | null = error ? { kind: 'error', text: error }
      : busy ? { kind: 'busy', text: 'Проверяем занятие…' }
      : message ? { kind: 'success', text: message } : null
    setPlannerStatus(current => status ? { ...status, source: 'manual' } : current?.source === 'manual' ? null : current)
  }, [busy, error, message])
  useEffect(() => {
    const controller = new AbortController()
    Promise.all([api<Lesson[]>('/api/planning/lessons', { signal: controller.signal }, session.token), api<Publication[]>('/api/planning/publications', { signal: controller.signal }, session.token), api<{ revision: number }>('/api/public/version', { signal: controller.signal, cache: 'no-store' })])
      .then(([rows, versions, version]) => { setLessons(rows); setPublications(versions); setPublicRevision(version.revision); setLoading(false) })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh])
  function reload() { setLoading(true); setRefresh(x => x + 1) }
  function reset() { setEditing(null); setInput(blank()); setDeleting(null); setConfirmPublish(false) }
  async function action(work: () => Promise<unknown>, success: string) {
    setBusy(true); setError(''); setMessage('')
    try { await work(); setMessage(success); reset() } catch (e) { setError(errorMessage(e)) }
    finally { setBusy(false); reload() }
  }
  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!input.groupId || !input.subjectId || !selectedTeacherAllowed || !input.roomId) {
      setError('Выбери группу, дисциплину, преподавателя и аудиторию из результатов поиска.')
      return
    }
    void action(async () => { const result = await api<{ validationWarnings?: string[] }>(`/api/planning/lessons${editing === null ? '' : `/${editing}`}`, { method: editing === null ? 'POST' : 'PUT', body: JSON.stringify(input) }, session.token); setValidationWarnings(result.validationWarnings ?? []) },
      publicRevision && publicRevision > 0 ? 'Пара сохранена в черновике. Чтобы показать её студентам, нажмите «Подготовить публикацию пары» на карточке.' : 'Пара сохранена в черновике. Студенты пока её не видят.')
  }
  async function suggest() {
    const slots = intervals.split(',').map(part => part.trim().split(/\s*[-–]\s*/)).map(parts => ({ startsAt: parts[0], endsAt: parts[1] }))
    if (slots.some(slot => !/^\d{2}:\d{2}$/.test(slot.startsAt ?? '') || !/^\d{2}:\d{2}$/.test(slot.endsAt ?? ''))) {
      setError('Укажите интервалы через запятую, например 09:00-10:30, 10:45-12:15.'); return
    }
    setBusy(true); setError(''); setMessage(''); setSuggestions(null)
    try {
      const result = await api<Suggestions>('/api/planning/suggestions', { method: 'POST', body: JSON.stringify({ groupId: input.groupId, subjectId: input.subjectId, date: input.date, slots, equipmentIds: input.equipmentIds }) }, session.token)
      setSuggestions(result)
      setMessage(result.options.length ? `Найдено вариантов: ${result.options.length}. Выберите подходящий ниже.` : 'На выбранное время подходящих вариантов не найдено.')
    } catch (e) {
      const failure = errorMessage(e)
      setError(slots.length === 1 && failure === 'Слишком много сочетаний для полной проверки занятости. Сократите число интервалов.'
        ? 'Автоподбор не завершился. Это не значит, что всё занято.'
        : failure)
    } finally { setBusy(false) }
  }
  const name = (kind: keyof Data, id: number) => data[kind].find(x => x.id === id)?.name ?? `Удалённая запись №${id}`
  const selectors: { field: 'groupId' | 'teacherId' | 'subjectId' | 'roomId'; kind: keyof Data; label: string; placeholder: string }[] = [
    { field: 'groupId', kind: 'groups', label: 'Группа занятия', placeholder: 'Например, ВИС31' }, { field: 'subjectId', kind: 'subjects', label: 'Дисциплина занятия', placeholder: 'Введи название или код дисциплины' },
    { field: 'teacherId', kind: 'teachers', label: 'Преподаватель занятия', placeholder: 'Введи фамилию преподавателя' }, { field: 'roomId', kind: 'rooms', label: 'Аудитория занятия', placeholder: 'Введи номер или название аудитории' },
  ]
  const qualifiedTeachers = data.teachers.filter(teacher => teacher.subjectIds.includes(input.subjectId))
  const selectedTeacherAllowed = qualifiedTeachers.some(teacher => teacher.id === input.teacherId)
  function select(field: 'groupId' | 'teacherId' | 'subjectId' | 'roomId', value: number) {
    setSuggestions(null)
    setInput(current => ({ ...current, [field]: value, ...(field === 'subjectId' && value !== 0 && !data.teachers.some(teacher => teacher.id === current.teacherId && teacher.subjectIds.includes(value)) ? { teacherId: 0 } : {}) }))
  }
  return <section aria-labelledby="planning-title">
    <PlannerStatusBar status={plannerStatus} onDismiss={() => {
      if (plannerStatus?.source === 'manual') { setError(''); setMessage('') }
      setPlannerStatus(null)
    }} />
    <h2 id="planning-title">Планирование расписания</h2>
    <p className="planning-intro">Сначала подготовьте данные, затем рассчитайте расписание и проверьте результат перед публикацией.</p>
    <div className="planning-steps" aria-label="Этапы создания расписания"><div><b>01</b><span><strong>Подготовьте</strong><small>Нагрузка и календарь</small></span></div><div><b>02</b><span><strong>Рассчитайте</strong><small>Проверьте ограничения</small></span></div><div><b>03</b><span><strong>Опубликуйте</strong><small>После просмотра изменений</small></span></div></div>
    {Object.values(data).some(entries => entries.some(e => e.characteristics?.status === 'test')) && <p role="note" className="source-notice">Часть вместимости и оснащения заполнена предположительно. Перед публикацией уточните реальные условия.</p>}
    {canEdit && <PublishedCorrectionPanel ref={correction} session={session} data={data} onPublished={reload} onStatus={reportCorrection} />}
    <div className="planning-sections">
    <WorkloadPanel session={session} data={data} loadingCatalog={loadingCatalog} draftRevision={draftRevision}
      onBulkApplied={() => setWorkloadRevision(value => value + 1)} onOpenCalculation={() => {
        const calculation = document.querySelector<HTMLDetailsElement>('#workload-calculation')
        if (!calculation) return
        calculation.open = true
        calculation.querySelector('summary')?.focus({ preventScroll: true })
        calculation.scrollIntoView({ block: 'start' })
      }} />
    <CalendarPanel session={session} />
    <UnavailabilityPanel session={session} data={data} loadingCatalog={loadingCatalog} availabilityRevision={availabilityRevision} />
    <WorkloadCalculationPanel session={session} data={data} workloadRevision={workloadRevision} onAvailabilityChanged={() => setAvailabilityRevision(value => value + 1)} onDraftChanged={() => setDraftRevision(value => value + 1)} />
    </div>
    <div className="other-methods"><h3>Другие способы работы</h3><p>Добавляйте отдельные занятия вручную или работайте с ранее загруженными данными.</p></div>
    <ImportPanel session={session} data={data} onCatalogApplied={onCatalogApplied} />
    <details className="card planning-option"><summary><span className="option-icon" aria-hidden="true">✎</span><span className="option-copy"><strong>Создание занятий вручную</strong><small>Добавьте отдельную пару и проверьте занятость ресурсов.</small></span></summary>
    <p>Здесь можно примерить занятия и проверить конфликты. Студенты видят только опубликованное расписание. Время московское.</p>
    {loading && <p role="status">Загружаем черновик…</p>}
    <button onClick={() => { setError(''); reload() }} disabled={busy || loading}>Обновить черновик</button>
    {!loading && <><h3>Занятия в черновике: {lessons.length}</h3><ul className="catalog-list">{lessons.map(lesson => <li key={lesson.id} className="card">
      <h4>{name('subjects', lesson.input.subjectId)} · {name('groups', lesson.input.groupId)}</h4>
      <p>{lesson.input.date} · {lesson.input.startsAt.slice(0, 5)}–{lesson.input.endsAt.slice(0, 5)}</p>
      <p>{name('teachers', lesson.input.teacherId)} · {name('rooms', lesson.input.roomId)}</p>
      <p>Оборудование: {(lesson.input.equipmentIds ?? []).map(id => name('equipment', id)).join(', ') || 'Не требуется'}</p>
      {canEdit && <div className="actions">
        {publicRevision !== null && publicRevision > 0 && <button type="button" disabled={busy} onClick={() => correction.current?.prepare(lesson.input)}>Подготовить публикацию пары</button>}
        <button disabled={busy} onClick={() => { reset(); setEditing(lesson.id); setInput({ ...lesson.input, startsAt: lesson.input.startsAt.slice(0, 5), endsAt: lesson.input.endsAt.slice(0, 5) }); setError('') }}>Изменить занятие №{lesson.id}</button><button disabled={busy} onClick={() => setDeleting(lesson.id)}>Удалить занятие №{lesson.id}</button></div>}
    </li>)}</ul>{!lessons.length && <p>Черновик пуст. Добавьте первое занятие.</p>}</>}
    {validationWarnings.map(w => <p role="note" key={w}>{w}</p>)}
    {deleting !== null && <div className="card"><p>Удалить занятие №{deleting} из черновика?</p><button disabled={busy} onClick={() => void action(() => api(`/api/planning/lessons/${deleting}`, { method: 'DELETE' }, session.token), 'Занятие удалено из черновика.')}>Подтвердить удаление занятия</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
    {canEdit && <form onSubmit={save} className="card"><h3>{editing === null ? 'Новое занятие' : `Изменение занятия №${editing}`}</h3><fieldset disabled={busy || loading || loadingCatalog}>
      {selectors.map(({ field, kind, label, placeholder }) => <CatalogSearchPicker key={field}
        id={`lesson-${field}`} label={label} options={field === 'teacherId' ? qualifiedTeachers : data[kind]}
        value={field === 'teacherId' && !input.subjectId ? 0 : input[field]}
        selectedName={input[field] ? name(kind, input[field]) : undefined}
        disabled={field === 'teacherId' && !input.subjectId}
        placeholder={field === 'teacherId' && !input.subjectId ? 'Сначала выбери дисциплину' : placeholder}
        onChange={id => select(field, id)} />)}
      {!!input.subjectId && !qualifiedTeachers.length && <p role="status">За этой дисциплиной пока не закреплены преподаватели. Назначьте их в разделе «Дисциплины».</p>}
      {!!input.subjectId && !!input.teacherId && !selectedTeacherAllowed && <p role="alert">Преподаватель больше не закреплён за дисциплиной. Выберите другого преподавателя или обновите закрепления.</p>}
      <label htmlFor="lesson-date">Дата занятия</label><input id="lesson-date" type="date" min="2000-01-01" max="2100-12-31" required value={input.date} onChange={e => { setSuggestions(null); setInput({ ...input, date: e.target.value }) }} />
      <label htmlFor="lesson-start">Начало занятия</label><input id="lesson-start" type="time" required value={input.startsAt} onChange={e => setInput({ ...input, startsAt: e.target.value })} />
      <label htmlFor="lesson-end">Окончание занятия</label><input id="lesson-end" type="time" required value={input.endsAt} onChange={e => setInput({ ...input, endsAt: e.target.value })} />
      <fieldset><legend>Необходимое оборудование</legend>{!data.equipment.length && <p>Оборудование не внесено в справочник. Если оно нужно для пары, открой <a href="/catalog" target="_blank" rel="noopener noreferrer">справочники (новая вкладка)</a> и добавь запись во вкладке «Оборудование». Если не нужно, продолжай без него. <button type="button" onClick={onCatalogApplied}>Обновить справочники</button></p>}{data.equipment.map(item => <label key={item.id} className="check"><input type="checkbox" checked={input.equipmentIds.includes(item.id)} onChange={() => { setSuggestions(null); setInput({ ...input, equipmentIds: input.equipmentIds.includes(item.id) ? input.equipmentIds.filter(x => x !== item.id) : [...input.equipmentIds, item.id] }) }} />{item.name}</label>)}</fieldset>
      {editing === null && <div className="card"><h4>Подобрать свободный вариант</h4><p>Выберите группу, дисциплину, дату и необходимое оборудование выше. Подбор найдёт подходящих преподавателей и аудитории на указанные интервалы.</p>
        <label htmlFor="suggestion-slots">Интервалы через запятую</label><input id="suggestion-slots" value={intervals} onChange={e => { setIntervals(e.target.value); setSuggestions(null) }} />
        <div className="actions">
          <SuggestionSlotPicker intervals={intervals} disabled={busy || loading || loadingCatalog}
            onApply={value => { setIntervals(value); setSuggestions(null); setError(''); setMessage('') }} />
          <button type="button" disabled={!input.groupId || !input.subjectId || !input.date} onClick={() => void suggest()}>Найти варианты</button>
        </div>
        {suggestions && <div><p role="status">Найдено вариантов: {suggestions.options.length}. Подходящих преподавателей: {suggestions.qualifiedTeachers}, аудиторий по требованиям: {suggestions.eligibleRooms}.</p><p>{suggestions.notice}</p>{suggestions.warnings.map(w => <p role="note" key={w}>{w}</p>)}
          <ul>{suggestions.options.map((option, index) => <li key={`${option.teacherId}-${option.roomId}-${option.startsAt}`}><button type="button" onClick={() => { setInput({ ...option, startsAt: option.startsAt.slice(0, 5), endsAt: option.endsAt.slice(0, 5) }); setSuggestions(null); setMessage('Вариант выбран. Проверьте поля и сохраните занятие.') }}>Выбрать вариант {index + 1}: {option.startsAt.slice(0, 5)}–{option.endsAt.slice(0, 5)}, {name('teachers', option.teacherId)}, {name('rooms', option.roomId)}</button></li>)}</ul></div>}
      </div>}
      <div className="actions"><button type="submit" disabled={!input.groupId || !input.subjectId || !selectedTeacherAllowed || !input.roomId}>Сохранить занятие</button>{editing !== null && <button type="button" onClick={reset}>Отменить изменение занятия</button>}</div>
    </fieldset></form>}
    {canEdit && <div className="card"><h3>Публикация ручного черновика</h3>
      {publicRevision === null ? <p>Не удалось проверить опубликованную версию. Обновите черновик.</p>
        : publicRevision > 0 ? <p>Уже есть опубликованное расписание. Ручной черновик не заменяет его. Для переноса используйте «Перенести опубликованную пару» выше.</p>
          : !lessons.length ? <p>Черновик пуст. Публиковать пока нечего.</p>
            : <button disabled={busy || loading} onClick={() => setConfirmPublish(true)}>Опубликовать первый ручной черновик</button>}
      {confirmPublish && publicRevision === 0 && lessons.length > 0 && <div><p>Опубликовать {lessons.length} занятий из ручного черновика?</p>
        <button disabled={busy || loading} onClick={() => void action(() => api('/api/planning/publish', { method: 'POST' }, session.token), 'Расписание опубликовано. Откройте вкладку «Расписание».')}>Подтвердить публикацию</button>
        <button disabled={busy} onClick={() => setConfirmPublish(false)}>Отмена</button>
      </div>}
    </div>}
    <h3>Последние версии</h3><ul>{publications.map(version => <li key={version.revision}>Версия №{version.revision} · {version.delivered ? 'Доставка подтверждена' : 'Доставка не подтверждена'} · {new Date(version.createdAt).toLocaleString('ru-RU', { timeZone: 'Europe/Moscow' })}{canEdit && !version.delivered && <button disabled={busy} onClick={() => void action(() => api(`/api/planning/publications/${version.revision}/retry`, { method: 'POST' }, session.token), `Доставка версии №${version.revision} подтверждена.`)}>Повторить доставку №{version.revision}</button>}</li>)}</ul>
    </details>
  </section>
}
