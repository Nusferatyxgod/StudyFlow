import { useEffect, useState } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'

type Calendar = { id: number; version: number; input: { name: string; from: string; to: string } }
type Workload = { id: number; version: number; input: { subjectId: number; kind: string; lessonCount: number; participants: { groupId: number; subgroup: number }[] } }
type Result = { placed: { workloadId: number; number: number; subjectId: number; kind: string; participants: { groupId: number; subgroup: number }[]; teacherId: number; roomId: number; date: string; startsAt: string; endsAt: string }[]; unplaced: { workloadId: number; count: number; reason: string }[]; warnings: string[]; notice: string }
export default function WorkloadCalculationPanel({ session, data }: { session: Session; data: Data }) {
  const [calendars, setCalendars] = useState<Calendar[]>([])
  const [workloads, setWorkloads] = useState<Workload[]>([])
  const [calendarId, setCalendarId] = useState(0)
  const [selected, setSelected] = useState<number[]>([])
  const [result, setResult] = useState<Result | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [refresh, setRefresh] = useState(0)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    Promise.all([api<Calendar[]>('/api/planning/calendars', { signal: controller.signal }, session.token), api<Workload[]>('/api/planning/workload', { signal: controller.signal }, session.token)])
      .then(([c, w]) => { setCalendars(c); setWorkloads(w); setLoading(false) }).catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh])
  async function calculate() {
    setBusy(true); setError(''); setResult(null)
    try { setResult(await api<Result>('/api/planning/workload-calculation/preview', { method: 'POST', body: JSON.stringify({ calendarId, workloadIds: selected }) }, session.token)) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  const name = (kind: keyof Data, id: number) => data[kind].find(x => x.id === id)?.name ?? `Удалённая запись №${id}`
  return <details className="card"><summary>Расчёт по нагрузке</summary>
    <p>Выберите сохранённый календарь и нагрузку. Поиск учитывает группы, подгруппы, преподавателей, аудитории, вместимость, оборудование, занятость и ограничения доступности. Это предварительный последовательный расчёт; применение и публикация результата ещё не реализованы.</p>
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем данные для расчёта…' : busy ? 'Выполняем расчёт…' : ''}</p>
    <button disabled={busy || loading} onClick={() => { setLoading(true); setResult(null); setCalendarId(0); setSelected([]); setRefresh(x => x + 1) }}>Обновить данные расчёта</button>
    <fieldset disabled={busy || loading || !canEdit}><label htmlFor="calculation-calendar">Календарь расчёта</label><select id="calculation-calendar" value={calendarId || ''} onChange={e => { setCalendarId(Number(e.target.value)); setResult(null) }}><option value="">Выберите календарь</option>{calendars.map(c => <option key={c.id} value={c.id}>{c.input.name} · {c.input.from} – {c.input.to}</option>)}</select>
      <fieldset><legend>Нагрузка для расчёта</legend>{workloads.map(w => <label className="check" key={w.id}><input type="checkbox" checked={selected.includes(w.id)} onChange={() => { setSelected(selected.includes(w.id) ? selected.filter(id => id !== w.id) : [...selected, w.id]); setResult(null) }} />№{w.id} · {name('subjects', w.input.subjectId)} · {w.input.kind} · {w.input.lessonCount} занятий · {w.input.participants.map(p => name('groups', p.groupId)).join(', ')}</label>)}{!workloads.length && <p>Добавьте нагрузку и обновите данные расчёта.</p>}</fieldset>
      <button type="button" disabled={!calendarId || !selected.length} onClick={() => void calculate()}>Рассчитать предварительно</button>
    </fieldset>
    {result && <div><h3>Предварительный результат</h3><p role="status">Размещено: {result.placed.length}; не размещено: {result.unplaced.reduce((sum, item) => sum + item.count, 0)}.</p><p>{result.notice}</p>
      {result.warnings.map(w => <p role="note" key={w}>{w}</p>)}
      {!!result.unplaced.length && <><h4>Не размещены</h4><ul>{result.unplaced.map(item => <li key={item.workloadId}>Нагрузка №{item.workloadId}: {item.count}. {item.reason}</li>)}</ul></>}
      {!!result.placed.length && <><h4>Предложенные занятия</h4><ul className="catalog-list">{result.placed.map(item => <li className="card" key={`${item.workloadId}-${item.number}`}><p>{item.date} · {item.startsAt.slice(0, 5)}–{item.endsAt.slice(0, 5)} · {name('subjects', item.subjectId)} · {item.kind}</p><p>{item.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {name('teachers', item.teacherId)} · {name('rooms', item.roomId)}</p></li>)}</ul></>}
    </div>}
  </details>
}
