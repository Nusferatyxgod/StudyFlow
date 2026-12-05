import CatalogSearchPicker from './CatalogSearchPicker'
import { useRef, useState } from 'react'
import type { ChangeEvent } from 'react'
import type { WorkloadOrigin } from './StudyPlanPreview'

type Row = { subject: string; subgroup: string; label: string; count: number; sourceRows: unknown[] }
type Estimate = { url: string; hash: string; groupName: string; groupId: string; year: string; first: string; last: string; context: string; rows: Row[] }
const object = (value: unknown): value is Record<string, unknown> => value !== null && typeof value === 'object' && !Array.isArray(value)
const text = (value: unknown) => typeof value === 'string' ? value : ''

function parseEstimate(value: unknown): Estimate {
  if (!object(value) || value.schema !== 'studyflow-observed-hours-estimate-1' || value.status !== 'approximation_from_observed_schedule' ||
      !object(value.snapshot) || !object(value.snapshot.group) || !object(value.snapshot.metadata) || !object(value.period) || !object(value.coverage) || !Array.isArray(value.estimates) || value.estimates.length > 10000)
    throw new Error('Не удалось прочитать отчёт оценки по расписанию.')
  const group = value.snapshot.group, metadata = value.snapshot.metadata
  const url = text(group.source_url), hash = text(group.source_sha256), groupName = text(group.name_source), groupId = String(group.id ?? ''), year = text(metadata.academicYear)
  const first = text(value.period.from), last = text(value.period.to)
  if (!url || url.length > 1000 || !/^[a-f\d]{64}$/i.test(hash) || !groupName || groupName.length > 200 || groupId.length > 100 || year.length > 100 || !/^\d{4}-\d{2}-\d{2}$/.test(first) || !/^\d{4}-\d{2}-\d{2}$/.test(last) || first > last)
    throw new Error('В отчёте не хватает данных группы, источника или периода.')
  const context = JSON.stringify({ period: value.period, metadata, group, coverage: value.coverage, notice: value.notice })
  if (context.length > 20000) throw new Error('Сведения об источнике слишком велики.')
  const rows = value.estimates.map(entry => {
    if (!object(entry) || !Array.isArray(entry.rows) || !Number.isInteger(entry.observed_rows) || entry.observed_rows !== entry.rows.length || entry.estimated_academic_hours !== entry.rows.length * 2)
      throw new Error('Число наблюдений в отчёте не совпадает со строками или часами.')
    const indices = new Set<number>()
    for (const row of entry.rows) {
      if (!object(row) || !Number.isInteger(row.source_index) || indices.has(row.source_index as number) || !object(row.source)) throw new Error('Исходные строки оценки некорректны или повторяются.')
      indices.add(row.source_index as number)
    }
    return { subject: text(entry.subject_source), subgroup: text(entry.subgroup_source), label: text(entry.group_label_source), count: entry.rows.length, sourceRows: entry.rows }
  })
  return { url, hash, groupName, groupId, year, first, last, context, rows }
}

export default function ObservedHoursPreview({ groups, onPrepare }: { groups: { id: number; name: string }[]; onPrepare: (origin: WorkloadOrigin, groupId: number | null) => void }) {
  const [data, setData] = useState<Estimate | null>(null)
  const [error, setError] = useState('')
  const [catalogGroup, setCatalogGroup] = useState('')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const requestId = useRef(0)
  async function readFile(event: ChangeEvent<HTMLInputElement>) {
    const current = ++requestId.current, file = event.target.files?.[0]
    event.target.value = ''; setData(null); setError(''); setCatalogGroup(''); setSearch(''); setPage(1)
    if (!file) return
    try {
      if (file.size > 12 * 1024 * 1024) throw new Error('Размер файла превышает 12 МБ.')
      const result = parseEstimate(JSON.parse(await file.text()) as unknown)
      if (current === requestId.current) setData(result)
    } catch (e) { if (current === requestId.current) setError(e instanceof Error ? e.message : 'Не удалось прочитать файл.') }
  }
  const rows = data?.rows.map((row, index) => ({ row, index })).filter(({ row }) => `${row.subject} ${row.subgroup} ${row.label}`.toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru'))) ?? []
  const pages = Math.max(1, Math.ceil(rows.length / 20)), currentPage = Math.min(page, pages)
  return <details className="calendar-section"><summary>Подготовить приблизительную нагрузку по расписанию</summary>
    <p>Для отсутствующего плана используйте сохранённый отчёт оценки. Это число наблюдаемых строк, не подтверждённые часы плана: замены, повторы и неполный период могут исказить результат. Подготовка заменит несохранённую форму.</p>
    <p><a href="/import-examples/observed-hours-example.json" download>Скачать пример оценки по расписанию (JSON)</a>. Данные вымышлены.</p>
    <label htmlFor="observed-hours-file">Файл оценки по расписанию</label><input id="observed-hours-file" type="file" accept=".json,application/json" onChange={e => void readFile(e)} />
    {error && <p role="alert" className="error">{error}</p>}
    {data && <><p>Группа источника: {data.groupName} · ID {data.groupId} · {data.year || 'год не указан'}. Период наблюдения: {data.first} – {data.last}. Подлинность файла не проверяется.</p>
      <CatalogSearchPicker id="observed-catalog-group" label="Соответствующая группа в StudyFlow для оценки" required={false}
        options={groups} value={Number(catalogGroup)} placeholder="Найди группу или выбери позже"
        onChange={value => setCatalogGroup(value ? String(value) : '')} />
      <p>Группу StudyFlow выберите вручную. Подгруппа источника не переносится автоматически; её необходимо проверить в форме.</p>
      <label htmlFor="observed-search">Поиск по оценке расписания</label><input id="observed-search" value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} />
      <p role="status">Найдено строк оценки: {rows.length} · страница {currentPage} из {pages}.</p>
      <ul className="catalog-list">{rows.slice((currentPage - 1) * 20, currentPage * 20).map(({ row, index }) => {
        const sourceCellsJson = JSON.stringify(row.sourceRows)
        const sourceValuesJson = JSON.stringify({ context: JSON.parse(data.context) as unknown, subject_source: row.subject, subgroup_source: row.subgroup, group_label_source: row.label, observed_rows: row.count })
        const canPrepare = row.count > 0 && row.count <= 1000 && sourceCellsJson.length <= 500000 && sourceValuesJson.length <= 20000
        return <li className="card" key={index}><strong>{row.subject || 'Дисциплина не указана'}</strong>
          <p>Подпись группы: {row.label || 'не указана'} · поле подгруппы: {row.subgroup || 'не указано'}</p>
          <p>Наблюдений: {row.count} · оценка: {row.count * 2} учебных ч. Вид занятия нужно выбрать вручную.</p>
          {canPrepare ? <button type="button" onClick={() => onPrepare({ sourceKind: 'observed_schedule', sourceUrl: data.url, sourceSha256: data.hash, sourceRowId: `estimate-${index}`, sourceValuesJson, sourceCellsJson, hourField: 'observed_pairs', sourceHours: String(row.count * 2), suggestedPairs: row.count, sourceGroupName: data.groupName, sourceGroupId: data.groupId, sourceAcademicYear: data.year || null }, catalogGroup && groups.some(group => String(group.id) === catalogGroup) ? Number(catalogGroup) : null)}>Подготовить оценку · наблюдений: {row.count}</button> : <p>Строку нельзя перенести: нет наблюдений, их больше 1000 или исходные данные превышают допустимый размер.</p>}
        </li>
      })}</ul>
      {pages > 1 && <div className="actions"><button type="button" disabled={currentPage === 1} onClick={() => setPage(currentPage - 1)}>Предыдущие строки оценки</button><button type="button" disabled={currentPage === pages} onClick={() => setPage(currentPage + 1)}>Следующие строки оценки</button></div>}
    </>}
  </details>
}
