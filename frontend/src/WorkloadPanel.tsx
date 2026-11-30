import { useEffect, useImperativeHandle, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'
import StudyPlanPreview from './StudyPlanPreview'
import type { WorkloadOrigin } from './StudyPlanPreview'
import ObservedHoursPreview from './ObservedHoursPreview'
import { mondayOf } from './academicWeek'
import type { SourceEditorProps } from './PlanningPanel'

type Participant = { groupId: number; subgroup: number }
type WeekTarget = { weekStart: string; lessonCount: number }
type Input = { kind: string; subjectId: number; participants: Participant[]; teacherIds: number[]; from: string; to: string; lessonCount: number; durationMinutes: number; equipmentIds: number[]; maxPerWeek: number | null; weekLabels: string[] | null; weekTargets?: WeekTarget[] | null; origin?: WorkloadOrigin | null }
type Item = { id: number; version: number; input: Input; assignedCount: number }
const blank = (): Input => ({ kind: '', subjectId: 0, participants: [], teacherIds: [], from: '', to: '', lessonCount: 0, durationMinutes: 0, equipmentIds: [], maxPerWeek: null, weekLabels: [] })

export default function WorkloadPanel({ session, data, loadingCatalog, draftRevision, ref, onChanged, onReturn }: SourceEditorProps & {
  session: Session; data: Data; loadingCatalog: boolean; draftRevision: number
}) {
  const [items, setItems] = useState<Item[]>([])
  const [input, setInput] = useState<Input>(blank)
  const [academicHours, setAcademicHours] = useState('')
  const [weekLabels, setWeekLabels] = useState('')
  const [editing, setEditing] = useState<Item | null>(null)
  const [deleting, setDeleting] = useState<Item | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [groupSearch, setGroupSearch] = useState('')
  const [groupPage, setGroupPage] = useState(1)
  const [teacherSearch, setTeacherSearch] = useState('')
  const [teacherPage, setTeacherPage] = useState(1)
  const details = useRef<HTMLDetailsElement>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useImperativeHandle(ref, () => ({
    open(id) {
      const item = items.find(row => row.id === id)
      if (!item || busy || loading || loadingCatalog || !canEdit) return false
      if (editing?.id !== id) edit(item)
      if (details.current) details.current.open = true
      requestAnimationFrame(() => heading.current?.focus())
      return true
    },
  }))
  useEffect(() => {
    const controller = new AbortController()
    api<Item[]>('/api/planning/workload', { signal: controller.signal }, session.token)
      .then(rows => { setItems(rows); setLoading(false) })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh, draftRevision])
  function reset() { setEditing(null); setDeleting(null); setInput(blank()); setAcademicHours(''); setWeekLabels(''); setGroupSearch(''); setGroupPage(1); setTeacherSearch(''); setTeacherPage(1) }
  function edit(item: Item) {
    reset()
    setEditing(item); setInput(item.input); setAcademicHours(String(item.input.lessonCount * 2))
    setWeekLabels((item.input.weekLabels ?? []).join(', ')); setError(''); setMessage('')
  }
  function reload() { setLoading(true); setRefresh(x => x + 1) }
  const parsedHours = /^\d+$/.test(academicHours) ? Number(academicHours) : NaN
  const invalidHours = academicHours !== '' && (!Number.isSafeInteger(parsedHours) || parsedHours < 2 || parsedHours > 2000 || parsedHours % 2 !== 0)
  function changeHours(value: string) {
    setAcademicHours(value)
    const hours = /^\d+$/.test(value) ? Number(value) : NaN
    setInput(current => ({ ...current, lessonCount: Number.isSafeInteger(hours) && hours >= 2 && hours <= 2000 && hours % 2 === 0 ? hours / 2 : 0 }))
  }
  function changeCount(value: string) {
    const count = Number(value)
    setInput(current => ({ ...current, lessonCount: count }))
    setAcademicHours(Number.isSafeInteger(count) && count >= 1 && count <= 1000 ? String(count * 2) : '')
  }
  const weekTargets = input.weekTargets ?? []
  const weeklyCount = weekTargets.reduce((sum, week) => sum + week.lessonCount, 0)
  const validPeriod = input.from >= '2000-01-01' && input.to <= '2100-12-31' &&
    input.from <= input.to && input.from.length === 10 && input.to.length === 10
  const firstWeek = validPeriod ? mondayOf(input.from).toISOString().slice(0, 10) : ''
  const invalidWeeks = weekTargets.length > 0 && (!validPeriod || weeklyCount !== input.lessonCount ||
    new Set(weekTargets.map(week => week.weekStart)).size !== weekTargets.length ||
    weekTargets.some(week => week.weekStart.length !== 10 || week.weekStart < firstWeek || week.weekStart > input.to ||
      mondayOf(week.weekStart).toISOString().slice(0, 10) !== week.weekStart ||
      !Number.isInteger(week.lessonCount) || week.lessonCount < 1 || week.lessonCount > (input.maxPerWeek ?? 1000)))

  function changeWeek(index: number, updated: Partial<WeekTarget>) {
    setInput(current => ({ ...current, weekTargets: weekTargets.map((week, i) => i === index ? { ...week, ...updated } : week) }))
  }

  function distributeWeeks() {
    const start = mondayOf(input.from)
    const end = mondayOf(input.to)
    const count = Math.round((end.getTime() - start.getTime()) / (7 * 24 * 60 * 60 * 1000)) + 1
    if (count < 1 || count > 110) {
      setError('Для равномерного распределения задайте период до 110 недель.')
      return
    }
    const base = Math.floor(input.lessonCount / count)
    const extra = input.lessonCount % count
    // При малой нагрузке дополнительные пары распределяются по всему периоду.
    const targets = Array.from({ length: count }, (_, index) => {
      const week = { weekStart: start.toISOString().slice(0, 10),
        lessonCount: base + Math.ceil((index + 1) * extra / count) - Math.ceil(index * extra / count) }
      start.setUTCDate(start.getUTCDate() + 7)
      return week
    }).filter(week => week.lessonCount > 0)
    setError('')
    setInput(current => ({ ...current, weekTargets: targets }))
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); if (invalidHours || invalidWeeks) return
    setError(''); setMessage(''); setBusy(true)
    try {
      await api(`/api/planning/workload${editing ? `/${editing.id}` : ''}`, { method: editing ? 'PUT' : 'POST', body: JSON.stringify({ version: editing?.version ?? 0, input: { ...input, weekTargets: weekTargets.length ? weekTargets : null, weekLabels: weekLabels.split(',').map(x => x.trim()).filter(Boolean) } }) }, session.token)
      reset(); setMessage('Нагрузка сохранена. Занятия ещё не созданы.'); reload(); onChanged()
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function remove() {
    if (!deleting) return
    setError(''); setMessage(''); setBusy(true)
    try { await api(`/api/planning/workload/${deleting.id}?version=${deleting.version}`, { method: 'DELETE' }, session.token); reset(); setMessage('Запись нагрузки удалена.'); reload(); onChanged() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  const name = (kind: keyof Data, id: number) => data[kind].find(x => x.id === id)?.name ?? `Удалённая запись №${id}`
  const teachers = data.teachers.filter(t => t.subjectIds.includes(input.subjectId))
  const matchingTeachers = teachers.filter(t => t.name.toLocaleLowerCase('ru-RU').includes(teacherSearch.toLocaleLowerCase('ru-RU')))
  const teacherPages = Math.max(1, Math.ceil(matchingTeachers.length / 25)), visibleTeacherPage = Math.min(teacherPage, teacherPages)
  const filtered = items.filter(item => `${item.id} ${item.input.kind} ${name('subjects', item.input.subjectId)} ${item.input.participants.map(p => name('groups', p.groupId)).join(' ')} ${item.input.teacherIds.map(id => name('teachers', id)).join(' ')}`.toLocaleLowerCase('ru-RU').includes(search.toLocaleLowerCase('ru-RU')))
  const pages = Math.max(1, Math.ceil(filtered.length / 25)), visiblePage = Math.min(page, pages)
  const matchingGroups = data.groups.filter(group => group.name.toLocaleLowerCase('ru-RU').includes(groupSearch.toLocaleLowerCase('ru-RU')))
  const groupPages = Math.max(1, Math.ceil(matchingGroups.length / 25)), visibleGroupPage = Math.min(groupPage, groupPages)
  const possibleDuplicates = input.origin && !input.origin.sourceKind && input.participants.length ? items.filter(item => {
    const original = item.input.origin, selected = input.origin!
    return item.id !== editing?.id && original && !original.sourceKind && original.sourceUrl === selected.sourceUrl &&
      original.sourceSha256.toLowerCase() === selected.sourceSha256.toLowerCase() && original.sourceRowId === selected.sourceRowId && original.hourField === selected.hourField &&
      item.input.participants.some(existing => input.participants.some(current => current.groupId === existing.groupId && (current.subgroup === 0 || existing.subgroup === 0 || current.subgroup === existing.subgroup)))
  }) : []
  function toggle(field: 'teacherIds' | 'equipmentIds', id: number) {
    setInput(x => ({ ...x, [field]: x[field].includes(id) ? x[field].filter(value => value !== id) : [...x[field], id] }))
  }
  function prepareStudyPlan(kind: string, origin: WorkloadOrigin, groupId: number | null, discipline: string) {
    const title = discipline.trim().toLocaleLowerCase('ru-RU')
    const matches = title ? data.subjects.filter(subject => subject.name.trim().toLocaleLowerCase('ru-RU') === title) : []
    const subject = matches.length === 1 ? matches[0] : null
    reset()
    setInput({ ...blank(), kind, subjectId: subject?.id ?? 0, lessonCount: origin.suggestedPairs,
      participants: groupId ? [{ groupId, subgroup: 0 }] : [], origin })
    setAcademicHours(String(origin.suggestedPairs * 2))
    setError('')
    setMessage(subject
      ? 'Дисциплина подставлена по совпадению названия. Проверьте её, группу и профиль. Задайте период, длительность и преподавателей.'
      : 'Выберите дисциплину из справочника. Проверьте группу и профиль. Задайте период, длительность и преподавателей.')
  }
  return <details ref={details} className="card planning-option"><summary><span className="option-icon" aria-hidden="true">01</span><span className="option-copy"><strong>Учебная нагрузка</strong><small>Укажите дисциплины, группы и количество занятий.</small></span></summary>
    <p>Здесь задаются потребности в занятиях для расчёта. Сохранение нагрузки не создаёт и не публикует расписание. Длительность указывается в астрономических минутах.</p>
    {canEdit && <StudyPlanPreview groups={data.groups} onPrepare={prepareStudyPlan} />}
    {canEdit && <ObservedHoursPreview groups={data.groups} onPrepare={(origin, groupId) => { reset(); setInput({ ...blank(), lessonCount: origin.suggestedPairs, participants: groupId ? [{ groupId, subgroup: 0 }] : [], origin }); setAcademicHours(String(origin.suggestedPairs * 2)); setError(''); setMessage('Подготовлена приблизительная оценка. Проверьте исходные данные, группу и подгруппу; задайте дисциплину, вид занятия, период и длительность.') }} />}
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем нагрузку…' : message}</p>
    <button disabled={busy || loading} onClick={reload}>Обновить нагрузку</button>
    {!loading && <><p>Записей нагрузки: {items.length}</p><label htmlFor="workload-search">Поиск нагрузки</label><input id="workload-search" value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} /><p>Найдено: {filtered.length}; страница {visiblePage} из {pages}.</p><ul className="catalog-list">{filtered.slice((visiblePage - 1) * 25, visiblePage * 25).map(item => <li className="card" key={item.id}>
      <h3>{name('subjects', item.input.subjectId)} · {item.input.kind}</h3>
      <p>{item.input.from} – {item.input.to} · {item.input.lessonCount} занятий по {item.input.durationMinutes} мин. · по правилу 2 ч./занятие: {item.input.lessonCount * 2} учебных ч.</p>
      <p>Сохранено в рассчитанных черновиках: {item.assignedCount} из {item.input.lessonCount}; осталось: {Math.max(0, item.input.lessonCount - item.assignedCount)}.</p>
      {item.assignedCount > item.input.lessonCount && <p role="alert">В черновиках больше занятий, чем указано в нагрузке. Исправьте нагрузку или черновики.</p>}
      <p>Максимум в неделю: {item.input.maxPerWeek ?? 'не задан'}</p>
      {!!item.input.weekTargets?.length && <details><summary>Недельная нагрузка · {item.input.weekTargets.length} недель</summary>
        <ul>{item.input.weekTargets.map(week => <li key={week.weekStart}>С {week.weekStart} · {week.lessonCount * 2} уч. ч.</li>)}</ul>
      </details>}
      <p>Разрешённые типы недель: {(item.input.weekLabels ?? []).join(', ') || 'все'}</p>
      <p>Участники: {item.input.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ', вся группа'}`).join('; ')}</p>
      <p>Допустимые преподаватели: {item.input.teacherIds.map(id => name('teachers', id)).join(', ') || 'не указаны'}</p>
      <p>Необходимое оборудование: {item.input.equipmentIds.map(id => name('equipment', id)).join(', ') || 'не задано'}</p>
      {item.input.origin && <p>{item.input.origin.sourceKind === 'observed_schedule' ? 'Приблизительная оценка по расписанию' : 'Основание'}: {item.input.origin.sourceUrl} · строка {item.input.origin.sourceRowId} · исходно {item.input.origin.sourceHours} ч., предложено {item.input.origin.suggestedPairs} пар. Значения нагрузки могли быть изменены вручную.</p>}
      {item.input.origin?.sourceGroupName && <p>При подготовке выбрана группа источника: {item.input.origin.sourceGroupName}{item.input.origin.sourceGroupId ? ` · ID ${item.input.origin.sourceGroupId}` : ''}{item.input.origin.sourceAcademicYear ? ` · ${item.input.origin.sourceAcademicYear}` : ''}. Участники нагрузки могли измениться.</p>}
      {item.input.origin && <details><summary>Исходные поля выбранной строки</summary><p>SHA-256 источника по отчёту: {item.input.origin.sourceSha256}</p><pre className="study-plan-source">{item.input.origin.sourceValuesJson}</pre><details><summary>{item.input.origin.sourceKind === 'observed_schedule' ? 'Исходные наблюдения' : 'Исходные ячейки и ссылки'}</summary><pre className="study-plan-source">{item.input.origin.sourceCellsJson}</pre></details></details>}
      {canEdit && <div className="actions"><button disabled={busy} onClick={() => edit(item)}>Изменить нагрузку №{item.id}</button><button disabled={busy} onClick={() => setDeleting(item)}>Удалить нагрузку №{item.id}</button></div>}
    </li>)}</ul>{!items.length && <p>Записей пока нет.</p>}{!!items.length && !filtered.length && <p>По запросу нагрузка не найдена.</p>}{pages > 1 && <div className="actions"><button disabled={busy || visiblePage <= 1} onClick={() => setPage(visiblePage - 1)}>Предыдущая страница нагрузки</button><button disabled={busy || visiblePage >= pages} onClick={() => setPage(visiblePage + 1)}>Следующая страница нагрузки</button></div>}</>}
    {deleting && <div className="card"><p>Удалить нагрузку №{deleting.id}?</p><button disabled={busy} onClick={() => void remove()}>Подтвердить удаление нагрузки</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
    {canEdit && <form className="card calendar-form workload-form" onSubmit={save}><div className="calendar-form-heading"><div><p className="section-kicker">НАСТРОЙКА НАГРУЗКИ</p><h3 ref={heading} tabIndex={-1}>{editing ? `Изменение нагрузки №${editing.id}` : 'Новая нагрузка'}</h3><p>Опишите занятие, выберите участников и подходящих преподавателей.</p></div><span className="calendar-badge">Черновик формы</span></div><fieldset disabled={busy || loading || loadingCatalog}>
      {input.origin && <p role="note">{input.origin.sourceKind === 'observed_schedule' ? 'Приблизительная оценка по расписанию' : 'Источник: учебный план'}: {input.origin.sourceUrl} · строка {input.origin.sourceRowId} · {input.origin.sourceHours} ч. → {input.origin.suggestedPairs} пар. Текущие значения можно изменить; исходные сведения сохранятся вместе с нагрузкой.</p>}
      {input.origin && !input.origin.sourceKind && <p>Возможные повторы проверяются по загруженным записям и точной версии источника. Обновите нагрузку, если её менял другой диспетчер; похожие строки из другого файла автоматически не сопоставляются.</p>}
      {input.origin?.sourceGroupName && <p>Выбранная группа источника: {input.origin.sourceGroupName}{input.origin.sourceGroupId ? ` · ID ${input.origin.sourceGroupId}` : ''}{input.origin.sourceAcademicYear ? ` · ${input.origin.sourceAcademicYear}` : ''}. Проверьте соответствие участников и подгруппы ниже.</p>}
      {!!possibleDuplicates.length && <div className="card" role="note" aria-label="Возможное повторение нагрузки"><strong>Возможно, эта строка плана уже использована</strong><p>Найдена та же строка источника и пересекающиеся участники. Проверьте, не учитываются ли часы дважды; отдельные периоды или разделение нагрузки могут быть намеренными. Это предупреждение не запрещает сохранение.</p><ul>{possibleDuplicates.map(item => <li key={item.id}>Нагрузка №{item.id} · {name('subjects', item.input.subjectId)} · {item.input.kind} · {item.input.lessonCount} занятий · {item.input.from} – {item.input.to} · {item.input.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ', вся группа'}`).join('; ')}</li>)}</ul></div>}
      <section className="calendar-section" aria-labelledby="workload-basic-title"><div className="calendar-section-heading"><span>01</span><div><h4 id="workload-basic-title">Основные сведения</h4><p>Все поля в этом блоке обязательны.</p></div></div><div className="workload-grid">
      <div><label htmlFor="workload-subject">Дисциплина нагрузки</label><select id="workload-subject" required value={input.subjectId || ''} onChange={e => { setTeacherSearch(''); setTeacherPage(1); setInput({ ...input, subjectId: Number(e.target.value), teacherIds: [] }) }}><option value="">Выберите дисциплину</option>{data.subjects.map(x => <option value={x.id} key={x.id}>{x.name}</option>)}</select></div>
      <div><label htmlFor="workload-kind">Вид занятия</label><input id="workload-kind" required maxLength={100} value={input.kind} onChange={e => setInput({ ...input, kind: e.target.value })} placeholder="Например, лекция" /></div>
      <div><label htmlFor="workload-from">Начало периода</label><input id="workload-from" type="date" min="2000-01-01" max="2100-12-31" required value={input.from} onChange={e => setInput({ ...input, from: e.target.value })} /></div>
      <div><label htmlFor="workload-to">Конец периода</label><input id="workload-to" type="date" min="2000-01-01" max="2100-12-31" required value={input.to} onChange={e => setInput({ ...input, to: e.target.value })} /></div>
      <div><label htmlFor="workload-hours">Учебные часы этого вида занятий</label><input id="workload-hours" type="text" inputMode="numeric" value={academicHours} aria-invalid={invalidHours} aria-describedby="workload-hours-help" onChange={e => changeHours(e.target.value)} /><p id="workload-hours-help">Одна пара — два учебных часа. Указывайте часы именно лекций, практик или лабораторных, а не общие часы дисциплины. Длительность пары в минутах задаётся отдельно.</p>{invalidHours && <p role="alert">Введите чётное число учебных часов от 2 до 2000. Нечётные часы не округляются.</p>}</div>
      <div><label htmlFor="workload-count">Количество занятий</label><input id="workload-count" type="number" min={1} max={1000} required value={input.lessonCount || ''} onChange={e => changeCount(e.target.value)} /></div>
      <div><label htmlFor="workload-duration">Длительность занятия, минут</label><input id="workload-duration" type="number" min={1} max={720} required value={input.durationMinutes || ''} onChange={e => setInput({ ...input, durationMinutes: Number(e.target.value) })} /></div></div></section>
      <fieldset className="calendar-section"><legend>Дополнительные ограничения <span className="calendar-optional">необязательно</span></legend>
      <label htmlFor="workload-weekly">Максимум занятий в неделю (пусто — без ограничения)</label><input id="workload-weekly" type="number" min={1} max={50} value={input.maxPerWeek ?? ''} onChange={e => setInput({ ...input, maxPerWeek: e.target.value === '' ? null : Number(e.target.value) })} /><p>Неделя считается с понедельника по воскресенье. Верхняя и нижняя недели не определяются автоматически.</p>
      <label htmlFor="workload-week-labels">Разрешённые типы недель через запятую (пусто — все)</label><input id="workload-week-labels" value={weekLabels} onChange={e => setWeekLabels(e.target.value)} /><p>Названия должны совпадать с явной разметкой календаря. Неразмеченные недели при заданных типах не используются.</p>
      </fieldset>
      <fieldset className="calendar-section"><legend>Недельная нагрузка <span className="calendar-optional">необязательно</span></legend>
        <p>Укажите понедельники нужных недель и часы по каждой. При заполненном плане пары ставятся только в указанные недели.</p>
        {weekTargets.map((week, index) => <div className="workload-week-row" key={index}>
          <label>Понедельник недели {index + 1}<input type="date" required min={firstWeek || undefined} max={input.to || undefined} value={week.weekStart} onChange={e => changeWeek(index, { weekStart: e.target.value })} /></label>
          <label>Учебные часы недели {index + 1}<input type="number" required min={2} max={(input.maxPerWeek ?? 1000) * 2} step={2} value={week.lessonCount ? week.lessonCount * 2 : ''} onChange={e => changeWeek(index, { lessonCount: Number(e.target.value) / 2 })} /></label>
          <button type="button" aria-label={`Убрать неделю ${index + 1}`} onClick={() => setInput({ ...input, weekTargets: weekTargets.filter((_, i) => i !== index) })}>Убрать</button>
        </div>)}
        <div className="actions">
          <button type="button" disabled={weekTargets.length >= 110} onClick={() => setInput({ ...input, weekTargets: [...weekTargets, { weekStart: '', lessonCount: 0 }] })}>Добавить неделю</button>
          <button type="button" disabled={weekTargets.length > 0 || !validPeriod || !input.lessonCount || invalidHours} onClick={distributeWeeks}>Распределить часы по периоду</button>
        </div>
        {!!weekTargets.length && <p>Распределено {weeklyCount * 2} из {input.lessonCount * 2} уч. ч.</p>}
        {invalidWeeks && <p role="alert">Проверьте даты понедельников, недельный максимум и сумму учебных часов.</p>}
      </fieldset>
      <fieldset className="calendar-section"><legend>Группы и подгруппы</legend><p>Отметьте участников общей пары; 0 означает всю группу. Выбранные группы сохраняются при поиске и переходе между страницами.</p>
        {!!input.participants.length && <div><p>Выбрано групп: {input.participants.length}</p>{input.participants.filter(p => data.groups.some(g => g.id === p.groupId)).map(p => <div key={p.groupId}><label>Подгруппа {name('groups', p.groupId)}<input type="number" min={0} max={100} value={p.subgroup} onChange={e => setInput({ ...input, participants: input.participants.map(item => item.groupId === p.groupId ? { ...item, subgroup: Number(e.target.value) } : item) })} /></label><button type="button" onClick={() => setInput({ ...input, participants: input.participants.filter(item => item.groupId !== p.groupId) })}>Убрать группу {name('groups', p.groupId)}</button></div>)}</div>}
        <label htmlFor="workload-group-search">Поиск группы для нагрузки</label><input id="workload-group-search" value={groupSearch} onChange={e => { setGroupSearch(e.target.value); setGroupPage(1) }} /><p>Найдено групп: {matchingGroups.length}; страница {visibleGroupPage} из {groupPages}.</p>
        {matchingGroups.slice((visibleGroupPage - 1) * 25, visibleGroupPage * 25).map(g => { const selected = input.participants.some(p => p.groupId === g.id); return <label className="check" key={g.id}><input type="checkbox" checked={selected} onChange={() => setInput({ ...input, participants: selected ? input.participants.filter(p => p.groupId !== g.id) : [...input.participants, { groupId: g.id, subgroup: 0 }] })} />{g.name}</label> })}
        {groupPages > 1 && <div className="actions"><button type="button" disabled={visibleGroupPage <= 1} onClick={() => setGroupPage(visibleGroupPage - 1)}>Предыдущие группы нагрузки</button><button type="button" disabled={visibleGroupPage >= groupPages} onClick={() => setGroupPage(visibleGroupPage + 1)}>Следующие группы нагрузки</button></div>}
      </fieldset>
      <fieldset className="calendar-section"><legend>Допустимые преподаватели</legend><p>Не выбирайте преподавателей, если назначение пока неизвестно. Для расчёта потребуется хотя бы один подходящий преподаватель. Выбор сохраняется при поиске и переходе между страницами.</p>
        {!!input.teacherIds.length && <p>Выбраны: {input.teacherIds.map(id => name('teachers', id)).join(', ')}</p>}
        <label htmlFor="workload-teacher-search">Поиск преподавателя для нагрузки</label><input id="workload-teacher-search" value={teacherSearch} onChange={e => { setTeacherSearch(e.target.value); setTeacherPage(1) }} /><p>Найдено преподавателей: {matchingTeachers.length}; страница {visibleTeacherPage} из {teacherPages}.</p>
        {matchingTeachers.slice((visibleTeacherPage - 1) * 25, visibleTeacherPage * 25).map(t => <label className="check" key={t.id}><input type="checkbox" checked={input.teacherIds.includes(t.id)} onChange={() => toggle('teacherIds', t.id)} />{t.name}</label>)}{!teachers.length && <p>Закреплённые преподаватели не найдены.</p>}
        {teacherPages > 1 && <div className="actions"><button type="button" disabled={visibleTeacherPage <= 1} onClick={() => setTeacherPage(visibleTeacherPage - 1)}>Предыдущие преподаватели нагрузки</button><button type="button" disabled={visibleTeacherPage >= teacherPages} onClick={() => setTeacherPage(visibleTeacherPage + 1)}>Следующие преподаватели нагрузки</button></div>}
      </fieldset>
      <fieldset className="calendar-section"><legend>Требуемое оборудование <span className="calendar-optional">необязательно</span></legend><p className="calendar-hint">Отметьте только то, что требуется этому виду занятия.</p>{data.equipment.map(x => <label className="check" key={x.id}><input type="checkbox" checked={input.equipmentIds.includes(x.id)} onChange={() => toggle('equipmentIds', x.id)} />{x.name}</label>)}</fieldset>
      {input.participants.filter(p => !data.groups.some(g => g.id === p.groupId)).map(p => <p key={p.groupId} role="alert">Группа №{p.groupId} удалена. <button type="button" onClick={() => setInput({ ...input, participants: input.participants.filter(x => x.groupId !== p.groupId) })}>Убрать группу №{p.groupId}</button></p>)}
      {input.teacherIds.filter(id => !teachers.some(t => t.id === id)).map(id => <p key={id} role="alert">Преподаватель {name('teachers', id)} удалён или не закреплён за дисциплиной. <button type="button" onClick={() => toggle('teacherIds', id)}>Убрать преподавателя №{id}</button></p>)}
      {input.equipmentIds.filter(id => !data.equipment.some(x => x.id === id)).map(id => <p key={id} role="alert">Оборудование №{id} удалено. <button type="button" onClick={() => toggle('equipmentIds', id)}>Убрать оборудование №{id}</button></p>)}
      <div className="calendar-save"><p>{input.participants.length ? 'Сохранение нагрузки не публикует расписание.' : 'Для сохранения выберите хотя бы одну группу.'}</p><div className="actions"><button type="submit" disabled={!input.participants.length || invalidHours || invalidWeeks}>Сохранить нагрузку</button>{editing && <button type="button" onClick={reset}>Отменить изменение нагрузки</button>}</div></div>
    </fieldset>
      {onReturn && <button type="button" disabled={busy} onClick={onReturn}>Вернуться к проверке данных</button>}
    </form>}
  </details>
}
