import { useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import type { Data, Session } from './CatalogPanel'

type Input = { name: string; capacity: number | null; roomType: string | null; studentCount: number | null; code: string | null; equipmentKnown: boolean }
type Row = { key: string; kind: keyof Data; externalId: string; input: Input; before: Input | null; targetId: number | null; action: string; candidates: number[]; message: string | null }
type Plan = { id: string; namespace: string; created: number; updated: number; unchanged: number; conflicts: number; skipped: number; warnings: string[]; rows: Row[] }
const labels = { rooms: 'Аудитории', groups: 'Группы', teachers: 'Преподаватели', subjects: 'Дисциплины', equipment: 'Оборудование' }
const actions: Record<string, string> = { create: 'Создание', update: 'Обновление', unchanged: 'Без изменений', conflict: 'Нужно решение', skip: 'Пропуск' }
function describe(kind: keyof Data, entry: Input | null) {
  if (!entry) return 'Нет записи'
  return `${entry.name}${kind === 'rooms' ? ` · мест: ${entry.capacity ?? 'неизвестно'} · тип: ${entry.roomType ?? 'неизвестен'} · оснащение ${entry.equipmentKnown ? 'подтверждено' : 'неизвестно'}` : kind === 'groups' ? ` · студентов: ${entry.studentCount ?? 'неизвестно'}` : kind === 'subjects' ? ` · код: ${entry.code ?? 'неизвестен'}` : ''}`
}
export default function CatalogImportPanel({ session, data, onApplied, sourceDraftId, sourceNamespace = 'dgtu' }: { session: Session; data: Data; onApplied: () => void; sourceDraftId?: string; sourceNamespace?: string }) {
  const [files, setFiles] = useState<File[]>([])
  const [selectedFiles, setSelectedFiles] = useState<string[]>([])
  const [namespace, setNamespace] = useState(sourceNamespace)
  const [choices, setChoices] = useState<Record<string, number>>({})
  const [plan, setPlan] = useState<Plan | null>(null)
  const [changed, setChanged] = useState(false)
  const [applied, setApplied] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [page, setPage] = useState(1)
  const [search, setSearch] = useState('')
  async function loadSavedSource() {
    if (!sourceDraftId) return
    setBusy(true); setError(''); setMessage('')
    try {
      const source = await api<{ name: string; content: string }[]>(`/api/planning/imports/${sourceDraftId}/catalog-files`, { method: 'POST' }, session.token)
      setFiles(source.map(f => new File([Uint8Array.from(atob(f.content), c => c.charCodeAt(0))], f.name, { type: 'application/json' })))
      setSelectedFiles(source.map(f => f.name))
      setChoices({}); setPlan(null); setApplied(false); setChanged(false)
      setMessage('Справочники взяты из сохранённого снимка. Посмотрите изменения и подтвердите сохранение в общую БД.')
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function preview(event: FormEvent) {
    event.preventDefault(); setError(''); setMessage('')
    const selected = files.filter(f => selectedFiles.includes(f.name))
    if (selected.length < 1 || selected.length > 5 || selected.reduce((sum, f) => sum + f.size, 0) > 16 * 1024 * 1024) { setError('Выберите 1–5 справочников, до 16 МиБ.'); return }
    setBusy(true)
    const selectedKinds = selected.map(f => f.name.replace('.json', ''))
    const body = new FormData(); body.append('namespace', namespace); body.append('choices', JSON.stringify(Object.fromEntries(Object.entries(choices).filter(([key]) => selectedKinds.some(kind => key.startsWith(`${kind}:`))))))
    for (const file of selected) body.append('files', file, file.name)
    try { setPlan(await api<Plan>('/api/catalog/imports/preview', { method: 'POST', body }, session.token)); setChanged(false); setApplied(false); setPage(1) }
    catch (e) { setError(errorMessage(e)); setPlan(null) } finally { setBusy(false) }
  }
  async function confirm() {
    if (!plan || changed) return
    setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<{ message: string }>(`/api/catalog/imports/${plan.id}/confirm`, { method: 'POST' }, session.token)
      setMessage(result.message); setApplied(true); onApplied()
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function archive() {
    if (!plan) return
    setBusy(true); setError('')
    try {
      const response = await fetch(`/api/catalog/imports/${plan.id}/source`, { method: 'POST', headers: { Authorization: `Bearer ${session.token}` } })
      if (!response.ok) throw new Error('Не удалось скачать исходные JSON.')
      const url = URL.createObjectURL(await response.blob()); const link = document.createElement('a'); link.href = url; link.download = `StudyFlow-catalog-source-${plan.id}.zip`; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000)
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  const rows = plan?.rows.filter(row => `${labels[row.kind]} ${row.input.name} ${row.externalId}`.toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru'))) ?? []
  return <details className="card"><summary>Импорт справочников JSON</summary>
    <p>Выберите groups.json, teachers.json, subjects.json, rooms.json или equipment.json схемы 0.1. Можно загрузить один файл или несколько. Занятия не нужны. Связи оборудования и дисциплин преподавателей пока задаются вручную.</p>
    <p>Примеры файлов: <a href="/import-examples/catalog/groups.json" download>группы</a>{' · '}
      <a href="/import-examples/catalog/teachers.json" download>преподаватели</a>{' · '}
      <a href="/import-examples/catalog/subjects.json" download>дисциплины</a>{' · '}
      <a href="/import-examples/catalog/rooms.json" download>аудитории</a>{' · '}
      <a href="/import-examples/catalog/equipment.json" download>оборудование</a>. Названия файлов оставьте как есть.</p>
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status">{busy ? 'Обрабатываем справочники…' : message}</p>
    {sourceDraftId && <button disabled={busy} onClick={() => void loadSavedSource()}>Взять справочники из выбранного снимка</button>}
    <form onSubmit={preview}>
      <label>Постоянное название источника<input value={namespace} required maxLength={80} disabled={busy} onChange={e => { setNamespace(e.target.value); setChanged(true) }} /></label>
      <p>Для повторного импорта оставьте то же название, например dgtu: записи связываются по нему и исходным ID, а не по имени или дате выгрузки.</p>
      <label>JSON справочников<input type="file" multiple accept=".json,application/json" disabled={busy} onChange={e => { const chosen = Array.from(e.target.files ?? []); setFiles(chosen); setSelectedFiles(chosen.map(f => f.name)); setChoices({}); setPlan(null); setApplied(false) }} /></label>
      {!!files.length && <p>Выбраны: {files.map(f => f.name).join(', ')}.</p>}
      {files.length > 1 && <fieldset disabled={busy}><legend>Что сохранить в справочниках</legend><label className="check"><input type="checkbox" checked={selectedFiles.length === files.length} onChange={e => { setSelectedFiles(e.target.checked ? files.map(f => f.name) : []); setChanged(true) }} />Все справочники</label>{files.map(f => <label className="check" key={f.name}><input type="checkbox" checked={selectedFiles.includes(f.name)} onChange={e => { setSelectedFiles(old => e.target.checked ? [...old, f.name] : old.filter(n => n !== f.name)); setChanged(true) }} />{labels[f.name.replace('.json', '') as keyof Data]}</label>)}</fieldset>}
      <button type="submit" disabled={busy || !selectedFiles.length}>Посмотреть изменения справочников</button>
    </form>
    {plan && <>
      <p>Создать: {plan.created}; обновить: {plan.updated}; без изменений: {plan.unchanged}; требуют решения: {plan.conflicts}; пропустить: {plan.skipped}.</p>
      <ul>{plan.warnings.map(w => <li key={w}>{w}</li>)}</ul>
      <label>Поиск в импорте справочников<input value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} /></label>
      <ul>{rows.slice((page - 1) * 25, page * 25).map(row => <li key={row.key}>
        <h4>{labels[row.kind]} · {row.input.name || 'Без названия'} · {actions[row.action]}</h4>
        <p>Было: {describe(row.kind, row.before)}</p><p>Будет: {describe(row.kind, row.input)}</p>
        {row.message && <p>{row.message}</p>}
        <label>Сопоставление {row.externalId}<select disabled={busy || applied} value={choices[row.key] ?? row.targetId ?? ''} onChange={e => {
          const next = { ...choices }; if (e.target.value === '') delete next[row.key]; else next[row.key] = Number(e.target.value); setChoices(next); setChanged(true)
        }}><option value="">По исходному ID или новая запись</option><option value="0">Пропустить эту строку</option>{row.kind === 'teachers' && <option value="-1">Создать отдельного преподавателя</option>}
          {data[row.kind].map(entry => <option key={entry.id} value={entry.id}>№{entry.id} · {entry.name}{row.candidates.includes(entry.id) ? ' · совпадает имя' : ''}</option>)}
        </select></label>
      </li>)}</ul>
      <p>Страница {page} из {Math.max(1, Math.ceil(rows.length / 25))} · строк {rows.length}.</p>
      <button disabled={page <= 1 || busy} onClick={() => setPage(x => x - 1)}>Предыдущие записи импорта</button> <button disabled={page * 25 >= rows.length || busy} onClick={() => setPage(x => x + 1)}>Следующие записи импорта</button>
      {changed && <p>Сопоставления изменены. Нажмите «Посмотреть изменения справочников» ещё раз перед подтверждением.</p>}
      <div className="actions"><button disabled={busy || changed || applied || plan.conflicts > 0 || plan.created + plan.updated === 0} onClick={() => void confirm()}>Подтвердить импорт справочников</button><button disabled={busy} onClick={() => void archive()}>Скачать исходные JSON справочников</button></div>
    </>}
  </details>
}
