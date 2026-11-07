import { useEffect, useState } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'

type Calendar = { id: number; version: number; input: { name: string; from: string; to: string } }
type Workload = { id: number; version: number; input: { subjectId: number; kind: string; lessonCount: number; participants: { groupId: number; subgroup: number }[] } }
type Lesson = { workloadId: number; number: number; subjectId: number; kind: string; participants: { groupId: number; subgroup: number }[]; teacherId: number; roomId: number; date: string; startsAt: string; endsAt: string }
type Result = { calculationId: string; placed: Lesson[]; unplaced: { workloadId: number; count: number; reason: string }[]; warnings: string[]; notice: string }
type GeneratedDraft = { id: string; createdAt: string; lessons: Lesson[] }
type PublicationPlan = { draftId: string; id: string; baseRevision: number; added: number; updated: number; lessons: { id: number; date: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; participants: { group: string; subgroup: number }[] }[] }
export default function WorkloadCalculationPanel({ session, data }: { session: Session; data: Data }) {
  const [calendars, setCalendars] = useState<Calendar[]>([])
  const [workloads, setWorkloads] = useState<Workload[]>([])
  const [drafts, setDrafts] = useState<GeneratedDraft[]>([])
  const [calendarId, setCalendarId] = useState(0)
  const [selected, setSelected] = useState<number[]>([])
  const [result, setResult] = useState<Result | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [deleting, setDeleting] = useState<string | null>(null)
  const [publication, setPublication] = useState<PublicationPlan | null>(null)
  const [refresh, setRefresh] = useState(0)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    Promise.all([api<Calendar[]>('/api/planning/calendars', { signal: controller.signal }, session.token), api<Workload[]>('/api/planning/workload', { signal: controller.signal }, session.token), api<GeneratedDraft[]>('/api/planning/generated-drafts', { signal: controller.signal }, session.token)])
      .then(([c, w, d]) => { setCalendars(c); setWorkloads(w); setDrafts(d); setLoading(false) }).catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh])
  async function calculate() {
    setBusy(true); setError(''); setMessage(''); setResult(null)
    try { setResult(await api<Result>('/api/planning/workload-calculation/preview', { method: 'POST', body: JSON.stringify({ calendarId, workloadIds: selected }) }, session.token)) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function apply() {
    if (!result) return
    setBusy(true); setError(''); setMessage('')
    try {
      const saved = await api<{ message: string; warnings: string[] }>(`/api/planning/workload-calculation/${result.calculationId}/apply`, { method: 'POST' }, session.token)
      setMessage([saved.message, ...saved.warnings].join(' ')); setResult(null); setLoading(true); setRefresh(x => x + 1)
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function removeDraft() {
    if (!deleting) return
    setBusy(true); setError(''); setMessage('')
    try { await api(`/api/planning/generated-drafts/${deleting}`, { method: 'DELETE' }, session.token); setDeleting(null); setMessage('Черновик расчёта удалён.'); setLoading(true); setRefresh(x => x + 1) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function previewPublication(draftId: string) {
    setBusy(true); setError(''); setMessage(''); setPublication(null)
    try { const plan = await api<Omit<PublicationPlan, 'draftId'>>(`/api/planning/generated-drafts/${draftId}/publication-preview`, { method: 'POST' }, session.token); setPublication({ ...plan, draftId }) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function publish() {
    if (!publication) return
    setBusy(true); setError(''); setMessage('')
    try { const result = await api<{ message: string }>(`/api/planning/generated-drafts/${publication.draftId}/publication-plans/${publication.id}/confirm`, { method: 'POST' }, session.token); setMessage(result.message); setPublication(null) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  const name = (kind: keyof Data, id: number) => data[kind].find(x => x.id === id)?.name ?? `Удалённая запись №${id}`
  return <details className="card"><summary>Расчёт по нагрузке</summary>
    <p>Выберите сохранённый календарь и нагрузку. Поиск учитывает группы, подгруппы, преподавателей, аудитории, вместимость, оборудование, занятость и ограничения доступности. Полный результат можно сохранить в отдельный черновик, а затем отдельно просмотреть и подтвердить его публикацию.</p>
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем данные для расчёта…' : busy ? 'Обрабатываем запрос…' : message}</p>
    <button disabled={busy || loading} onClick={() => { setLoading(true); setResult(null); setCalendarId(0); setSelected([]); setRefresh(x => x + 1) }}>Обновить данные расчёта</button>
    <fieldset disabled={busy || loading || !canEdit}><label htmlFor="calculation-calendar">Календарь расчёта</label><select id="calculation-calendar" value={calendarId || ''} onChange={e => { setCalendarId(Number(e.target.value)); setResult(null) }}><option value="">Выберите календарь</option>{calendars.map(c => <option key={c.id} value={c.id}>{c.input.name} · {c.input.from} – {c.input.to}</option>)}</select>
      <fieldset><legend>Нагрузка для расчёта</legend>{workloads.map(w => <label className="check" key={w.id}><input type="checkbox" checked={selected.includes(w.id)} onChange={() => { setSelected(selected.includes(w.id) ? selected.filter(id => id !== w.id) : [...selected, w.id]); setResult(null) }} />№{w.id} · {name('subjects', w.input.subjectId)} · {w.input.kind} · {w.input.lessonCount} занятий · {w.input.participants.map(p => name('groups', p.groupId)).join(', ')}</label>)}{!workloads.length && <p>Добавьте нагрузку и обновите данные расчёта.</p>}</fieldset>
      <button type="button" disabled={!calendarId || !selected.length} onClick={() => void calculate()}>Рассчитать предварительно</button>
    </fieldset>
    {result && <div><h3>Предварительный результат</h3><p role="status">Размещено: {result.placed.length}; не размещено: {result.unplaced.reduce((sum, item) => sum + item.count, 0)}.</p><p>{result.notice}</p>
      {result.warnings.map(w => <p role="note" key={w}>{w}</p>)}
      {!!result.unplaced.length && <><h4>Не размещены</h4><ul>{result.unplaced.map(item => <li key={item.workloadId}>Нагрузка №{item.workloadId}: {item.count}. {item.reason}</li>)}</ul></>}
      {!!result.placed.length && <><h4>Предложенные занятия</h4><ul className="catalog-list">{result.placed.map(item => <li className="card" key={`${item.workloadId}-${item.number}`}><p>{item.date} · {item.startsAt.slice(0, 5)}–{item.endsAt.slice(0, 5)} · {name('subjects', item.subjectId)} · {item.kind}</p><p>{item.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {name('teachers', item.teacherId)} · {name('rooms', item.roomId)}</p></li>)}</ul></>}
      {canEdit && result.placed.length > 0 && !result.unplaced.length && <button disabled={busy} onClick={() => void apply()}>Сохранить результат в черновик</button>}
    </div>}
    <h3>Черновики расчёта</h3>{!drafts.length && <p>Сохранённых черновиков пока нет.</p>}
    {drafts.map(draft => <details className="card" key={draft.id}><summary>Черновик от {new Date(draft.createdAt).toLocaleString('ru-RU', { timeZone: 'Europe/Moscow' })} · занятий: {draft.lessons.length}</summary>
      <p>Занятия занимают ресурсы в планировании. Редактирование черновика пока не реализовано; после создания версии публикации его удаление заблокировано.</p>
      <ul>{draft.lessons.map(lesson => <li key={`${lesson.workloadId}-${lesson.number}`}>{lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {name('subjects', lesson.subjectId)} · {lesson.kind} · {lesson.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {name('teachers', lesson.teacherId)} · {name('rooms', lesson.roomId)}</li>)}</ul>
      {canEdit && <div className="actions"><button disabled={busy} onClick={() => void previewPublication(draft.id)}>Посмотреть публикацию черновика расчёта</button><button disabled={busy} onClick={() => setDeleting(draft.id)}>Удалить черновик расчёта</button></div>}
    </details>)}
    {publication && <div className="card"><h3>Просмотр публикации рассчитанного черновика</h3><p>Будет добавлено: {publication.added}; обновлено: {publication.updated}. Остальные опубликованные занятия сохраняются. Исходная публичная версия: {publication.baseRevision}.</p>
      <ul>{publication.lessons.map(lesson => <li key={lesson.id}>{lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {lesson.subject} · {lesson.participants.map(p => `${p.group}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {lesson.teacher} · {lesson.room}</li>)}</ul>
      <button disabled={busy} onClick={() => void publish()}>Подтвердить публикацию рассчитанного черновика</button> <button disabled={busy} onClick={() => setPublication(null)}>Отменить просмотр публикации</button>
    </div>}
    {deleting && <div className="card"><p>Удалить выбранный черновик расчёта и освободить его ресурсы? Публичное расписание не изменится.</p><button disabled={busy} onClick={() => void removeDraft()}>Подтвердить удаление черновика расчёта</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
  </details>
}
