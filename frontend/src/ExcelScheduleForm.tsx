import { useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'

type Headers = { sheets: string[]; name: string; headerRow: number; columns: Record<string, string>; required: string[]; optional: string[] }

export default function ExcelScheduleForm({ token, busy, onPreview }: {
  token: string; busy: boolean; onPreview: (body: FormData) => void
}) {
  const [file, setFile] = useState<File | null>(null)
  const [headers, setHeaders] = useState<Headers | null>(null)
  const [sheet, setSheet] = useState('')
  const [headerRow, setHeaderRow] = useState(1)
  const [mapping, setMapping] = useState<Record<string, string>>({})
  const [manual, setManual] = useState(false)
  const [reading, setReading] = useState(false)
  const [error, setError] = useState('')
  const headersCurrent = headers?.name === sheet && headers.headerRow === headerRow
  const mappedColumns = Object.values(mapping)
  const duplicate = new Set(mappedColumns).size !== mappedColumns.length
  const canPreview = !!file && (!manual || !!headersCurrent && !duplicate && headers.required.every(field => mapping[field]))

  function bodyForFile() {
    if (!file) return null
    if (file.size > 16 * 1024 * 1024) { setError('Книга Excel должна занимать до 16 МиБ.'); return null }
    const body = new FormData()
    body.append('file', file)
    return body
  }

  async function readHeaders(first = false) {
    const body = bodyForFile()
    if (!body) return
    body.append('sheet', first ? '' : sheet)
    body.append('headerRow', String(first ? 1 : headerRow))
    setReading(true); setError('')
    try {
      const data = await api<Headers>('/api/planning/imports/excel/inspect', { method: 'POST', body }, token)
      setHeaders(data); setSheet(data.name); setHeaderRow(data.headerRow || 1)
      const suggested: Record<string, string> = {}
      for (const field of [...data.required, ...data.optional]) {
        const matches = Object.entries(data.columns).filter(([, title]) => title.toLocaleLowerCase('ru') === field.toLocaleLowerCase('ru'))
        if (matches.length === 1) suggested[field] = matches[0][0]
      }
      setMapping(suggested)
    } catch (reason) { setError(errorMessage(reason)) } finally { setReading(false) }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setError('')
    const body = bodyForFile()
    if (!body || !canPreview) return
    if (manual) {
      body.append('sheet', sheet)
      body.append('headerRow', String(headerRow))
      body.append('mapping', JSON.stringify(mapping))
    }
    onPreview(body)
  }

  return <details className="card import-source"><summary>Загрузить расписание из Excel</summary>
    <p>Таблица .xlsx. Если нет своей, скачайте шаблон.</p>
    <form onSubmit={submit}><fieldset disabled={busy || reading}>
      <p>Выберите готовую книгу .xlsx или заполните шаблон.</p>
      <p><a href="/schedule-template.xlsx" download>Скачать шаблон Excel</a></p>
      <label>Файл расписания Excel<input type="file" accept=".xlsx" onChange={event => {
        setFile(event.target.files?.[0] ?? null); setManual(false); setHeaders(null)
        setSheet(''); setHeaderRow(1); setMapping({}); setError('')
      }} /></label>
      {error && <p role="alert" className="error">{error}</p>}
      <div className="actions">
        <button type="button" disabled={!file} aria-pressed={manual} onClick={() => {
          if (manual) { setManual(false); setError(''); return }
          setManual(true)
          if (!headers) void readHeaders(true)
        }}>Настроить лист и столбцы</button>
        <button type="submit" disabled={!canPreview}>Предварительный просмотр Excel</button>
      </div>
      {manual ? <>
        {reading && <p role="status">Читаем книгу…</p>}
        {headers && <>
          <p>Выберите лист и строку, где находятся названия столбцов.</p>
          <div className="workload-grid">
            <label>Лист Excel<select value={sheet} onChange={event => setSheet(event.target.value)}>
              {headers.sheets.map(name => <option key={name}>{name}</option>)}
            </select></label>
            <label>Строка заголовков<input type="number" min={1} max={1000} step={1} value={headerRow || ''}
              onChange={event => setHeaderRow(Number(event.target.value))} /></label>
          </div>
          <button type="button" disabled={!Number.isInteger(headerRow) || headerRow < 1 || headerRow > 1000}
            onClick={() => void readHeaders()}>Прочитать заголовки</button>
          {!headersCurrent && <p>Прочитайте заголовки выбранного листа перед сопоставлением.</p>}
          {headersCurrent && (Object.keys(headers.columns).length === 0
            ? <p>В выбранной строке заголовки отсутствуют.</p>
            : <fieldset><legend>Сопоставление столбцов</legend>
              <div className="workload-grid">{[...headers.required, ...headers.optional].map(field => <label key={field}>
                {field}{headers.required.includes(field) ? ' (обязательно)' : ''}
                <select aria-label={`Столбец для поля «${field}»`} value={mapping[field] ?? ''} onChange={event => {
                  const column = event.target.value
                  setMapping(current => {
                    const next = { ...current }
                    if (column) next[field] = column
                    else delete next[field]
                    return next
                  })
                }}><option value="">Выберите столбец</option>
                  {Object.entries(headers.columns).map(([column, title]) => <option key={column} value={column}>{column} · {title}</option>)}
                </select>
              </label>)}</div>
              {duplicate && <p role="alert">Каждый столбец книги можно выбрать только один раз.</p>}
            </fieldset>)}
        </>}
        {!headers && !reading && <button type="button" onClick={() => void readHeaders(true)}>Прочитать листы заново</button>}
      </> : <p>Шаблон использует лист «Расписание» и заголовки в первой строке.</p>}
    </fieldset></form>
  </details>
}
