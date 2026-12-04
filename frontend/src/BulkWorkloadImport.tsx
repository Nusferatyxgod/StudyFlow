import { useRef, useState, type FormEvent } from 'react'
import { api, errorMessage } from './api'
import './BulkWorkloadImport.css'

type PreviewItem = {
  row: number; group: string | null; subject: string | null; kind: string | null
  academicHours: number | null; pairs: number | null; teacher: string | null; equipment: string | string[] | null
  errors: string[]
}
type Preview = { items: PreviewItem[]; validCount: number; errorCount: number; totalPairs: number; previewToken: string | null }
type Applied = { createdCount: number; totalPairs: number; ids: number[] }
const endpoint = '/api/planning/workload/bulk'
const pageSize = 25

export default function BulkWorkloadImport({ token, onApplied, onOpenCalculation }: {
  token: string; onApplied: () => void; onOpenCalculation: () => void
}) {
  const [file, setFile] = useState<File | null>(null)
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [preview, setPreview] = useState<Preview | null>(null)
  const [applied, setApplied] = useState<Applied | null>(null)
  const [busy, setBusy] = useState<'preview' | 'apply' | null>(null)
  const pending = useRef(false)
  const [error, setError] = useState('')
  const [onlyErrors, setOnlyErrors] = useState(false)
  const [page, setPage] = useState(1)
  function invalidate() {
    setPreview(null); setApplied(null); setError(''); setPage(1); setOnlyErrors(false)
  }
  const validDates = from >= '2000-01-01' && to <= '2100-12-31' && from <= to && from.length === 10 && to.length === 10
  const fileFormat = file && /\.(xlsx|json)$/i.test(file.name)
  const canApply = Boolean(preview?.previewToken && preview.validCount > 0 && preview.errorCount === 0 && !preview.items.some(item => item.errors.length))
  function upload(tokenToApply?: string) {
    const body = new FormData()
    if (file) body.append('file', file)
    body.append('from', from)
    body.append('to', to)
    if (tokenToApply) body.append('previewToken', tokenToApply)
    return body
  }
  async function check(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!fileFormat || !validDates || pending.current) return
    pending.current = true
    invalidate()
    setBusy('preview')
    try {
      const value = await api<Preview>(endpoint + '/preview', { method: 'POST', body: upload() }, token)
      setPreview(value); setOnlyErrors(value.errorCount > 0)
    } catch (e) { setError(errorMessage(e)) }
    finally { pending.current = false; setBusy(null) }
  }
  async function apply() {
    if (!preview?.previewToken || !canApply || !fileFormat || !validDates || pending.current) return
    pending.current = true
    setError(''); setBusy('apply')
    try {
      const result = await api<Applied>(endpoint + '/apply', { method: 'POST', body: upload(preview.previewToken) }, token)
      setPreview(null); setApplied(result); onApplied()
    } catch (e) { setError(errorMessage(e)) }
    finally { pending.current = false; setBusy(null) }
  }
  const rows = preview?.items.filter(item => !onlyErrors || item.errors.length > 0) ?? []
  const pages = Math.max(1, Math.ceil(rows.length / pageSize))
  function display(value: string | string[] | number | null) {
    return Array.isArray(value) ? value.join(', ') || '—' : value || '—'
  }
  return <details className="bulk-workload">
    <summary><strong>Загрузить нагрузку из Excel или JSON</strong><small>Один файл и общий период вместо ввода каждой строки.</small></summary>
    <div className="bulk-workload__body">
      <p>Это учебная нагрузка для расчёта, а не готовое расписание. Укажите группу, дисциплину, вид занятия и учебные часы. Два учебных часа дают одну пару. Названия и оборудование должны совпадать со справочниками StudyFlow. Импорт не создаёт аудитории и не меняет закрепления преподавателей.</p>
      <p className="actions"><a href="/workload-template.xlsx" download>Скачать шаблон Excel</a><a href="/workload-example.json" download>Скачать пример JSON</a></p>
      {error && <p role="alert" className="error">{error}</p>}
      <form onSubmit={check}>
        <fieldset disabled={busy !== null}>
          <label htmlFor="bulk-workload-file">Файл нагрузки (.xlsx или .json)</label>
          <input id="bulk-workload-file" type="file" accept=".xlsx,.json" required
            onChange={event => { setFile(event.target.files?.[0] ?? null); invalidate() }} />
          {file && !fileFormat && <p role="alert">Выберите файл Excel .xlsx или файл .json.</p>}
          <div className="bulk-workload__period">
            <div><label htmlFor="bulk-workload-from">Начало общего периода</label><input id="bulk-workload-from" type="date" required
              min="2000-01-01" max="2100-12-31" value={from} onChange={event => { setFrom(event.target.value); invalidate() }} /></div>
            <div><label htmlFor="bulk-workload-to">Конец общего периода</label><input id="bulk-workload-to" type="date" required
              min={from || '2000-01-01'} max="2100-12-31" value={to} onChange={event => { setTo(event.target.value); invalidate() }} /></div>
          </div>
          {from && to && from > to && <p role="alert">Конец общего периода не может быть раньше начала.</p>}
          <button type="submit" disabled={!fileFormat || !validDates || busy !== null}>{busy === 'preview' ? 'Проверяем…' : 'Проверить файл нагрузки'}</button>
        </fieldset>
      </form>
      {preview && <section className="bulk-workload__preview" aria-label="Предпросмотр нагрузки">
        <h4>Результат проверки файла</h4>
        <p role="status" className="bulk-workload__stats">
          <span>Готово строк: {preview.validCount}</span><span>С ошибками: {preview.errorCount}</span><span>Пар к загрузке: {preview.totalPairs}</span>
        </p>
        {!!preview.errorCount && <><p>Ничего не сохранено. Исправьте указанные строки в файле или недостающие записи в справочниках, затем проверьте файл заново. <a href="/catalog" target="_blank" rel="noopener noreferrer">Открыть справочники в новой вкладке</a>.</p>
          <label className="check"><input type="checkbox" checked={onlyErrors} onChange={event => { setOnlyErrors(event.target.checked); setPage(1) }} />Показывать только строки с ошибками</label></>}
        {rows.length > 0 && <div className="bulk-workload__table-wrap" tabIndex={0} role="region" aria-label="Таблица строк нагрузки">
          <table className="bulk-workload__table">
            <thead><tr><th scope="col">Строка</th><th scope="col">Группа и дисциплина</th><th scope="col">Часы → пары</th><th scope="col">Преподаватель и оборудование</th><th scope="col">Проверка</th></tr></thead>
            <tbody>{rows.slice((page - 1) * pageSize, page * pageSize).map(item => <tr key={item.row} className={item.errors.length ? 'bulk-workload__invalid' : undefined}>
              <th scope="row">{item.row}</th>
              <td><strong>{display(item.group)} · {display(item.subject)}</strong><br />{display(item.kind)}</td>
              <td>{display(item.academicHours)} → {display(item.pairs)}</td>
              <td>{display(item.teacher)}<br /><small>{display(item.equipment)}</small></td>
              <td>{item.errors.length ? <ul>{item.errors.map((entry, index) => <li key={index}>{entry}</li>)}</ul> : 'Всё в порядке'}</td>
            </tr>)}</tbody>
          </table>
        </div>}
        {pages > 1 && <div className="actions bulk-workload__pages" aria-label="Страницы проверки нагрузки">
          <button type="button" disabled={page <= 1} onClick={() => setPage(value => value - 1)}>Назад</button>
          <span>Страница {page} из {pages}</span>
          <button type="button" disabled={page >= pages} onClick={() => setPage(value => value + 1)}>Дальше</button>
        </div>}
        <button className="bulk-workload__save" type="button" disabled={!canApply || busy !== null} onClick={() => void apply()}>
          {busy === 'apply' ? 'Сохраняем…' : 'Сохранить проверенную нагрузку'}
        </button>
      </section>}
      {applied && <section className="bulk-workload__success" aria-label="Нагрузка сохранена">
        <p role="status"><strong>Сохранено записей: {applied.createdCount} · пар: {applied.totalPairs}.</strong> Расписание ещё не составлено и не опубликовано.</p>
        <button type="button" onClick={onOpenCalculation}>Перейти к расчёту по нагрузке</button>
      </section>}
    </div>
  </details>
}
