import CatalogSearchPicker from './CatalogSearchPicker'
import { useRef, useState } from 'react'
import type { ChangeEvent } from 'react'

export type WorkloadOrigin = { sourceUrl: string; sourceSha256: string; sourceRowId: string; sourceValuesJson: string; sourceCellsJson: string; hourField: string; sourceHours: string; suggestedPairs: number; sourceGroupName?: string | null; sourceGroupId?: string | null; sourceAcademicYear?: string | null; sourceKind?: 'observed_schedule' | null }
type Row = { source_row_id: string; source_values: Record<string, unknown>; source_cells: unknown[] }
type SourceGroup = { name: string; id: string; year: string }
type Plan = { source: { url: string; sha256: string }; rows: Row[]; groups: SourceGroup[] }
const hourFields = [['lecture_hours', 'Лекция'], ['lesson_hours', 'Урок'], ['practice_hours', 'Практика'], ['lab_hours', 'Лабораторная']] as const
const text = (value: unknown) => typeof value === 'string' ? value : ''
const object = (value: unknown): value is Record<string, unknown> => value !== null && typeof value === 'object' && !Array.isArray(value)

function parsePlan(value: unknown): Plan {
  if (!object(value) || value.schema !== 'studyflow-dgtu-plan-observation-0.1' || !object(value.source) ||
      typeof value.source.url !== 'string' || value.source.url.length > 1000 ||
      typeof value.source.sha256 !== 'string' || !/^[a-f\d]{64}$/i.test(value.source.sha256) ||
      !Array.isArray(value.rows) || value.rows.length > 10000 || !Array.isArray(value.groups)) throw new Error('Не удалось прочитать отчёт учебного плана ДГТУ.')
  const rows = value.rows.map(row => {
    if (!object(row) || typeof row.source_row_id !== 'string' || !row.source_row_id.trim() || row.source_row_id.length > 200 ||
        !object(row.source_values) || !Array.isArray(row.source_cells) || JSON.stringify(row.source_values).length > 20000 || JSON.stringify(row.source_cells).length > 30000)
      throw new Error('В отчёте есть строка неизвестного формата.')
    return { source_row_id: row.source_row_id, source_values: row.source_values, source_cells: row.source_cells }
  })
  const groups: SourceGroup[] = value.groups.filter(object).map(group => ({ name: text(group.name), id: text(group.source_group_id), year: text(group.academic_year) })).filter(group => !!group.name)
  if (groups.length > 10000 || groups.some(group => group.name.length > 200 || group.id.length > 100 || group.year.length > 100)) throw new Error('В отчёте некорректный список групп.')
  return { source: { url: value.source.url, sha256: value.source.sha256 }, rows, groups }
}

export default function StudyPlanPreview({ groups, onPrepare }: { groups: { id: number; name: string }[]; onPrepare: (kind: string, origin: WorkloadOrigin, groupId: number | null) => void }) {
  const [plan, setPlan] = useState<Plan | null>(null)
  const [error, setError] = useState('')
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [sourceGroupIndex, setSourceGroupIndex] = useState('')
  const [catalogGroup, setCatalogGroup] = useState('')
  const [profile, setProfile] = useState('')
  const requestId = useRef(0)
  async function readFile(event: ChangeEvent<HTMLInputElement>) {
    const currentRequest = ++requestId.current
    const file = event.target.files?.[0]
    event.target.value = ''
    setPlan(null); setError(''); setSearch(''); setPage(1); setSourceGroupIndex(''); setCatalogGroup(''); setProfile('')
    if (!file) return
    try {
      if (file.size > 12 * 1024 * 1024) throw new Error('Размер файла превышает 12 МБ.')
      const parsed = parsePlan(JSON.parse(await file.text()) as unknown)
      if (currentRequest === requestId.current) setPlan(parsed)
    } catch (e) { if (currentRequest === requestId.current) setError(e instanceof Error ? e.message : 'Не удалось прочитать файл.') }
  }
  const profiles = Array.from(new Set(plan?.rows.map(row => text(row.source_values.profile)).filter(Boolean) ?? [])).sort((a, b) => a.localeCompare(b, 'ru'))
  const rows = plan?.rows.filter(row => (!profile || text(row.source_values.profile) === profile) && Object.values(row.source_values).some(v => text(v).toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru')))) ?? []
  const sourceGroup = sourceGroupIndex !== '' ? plan?.groups[Number(sourceGroupIndex)] : undefined
  const pages = Math.max(1, Math.ceil(rows.length / 20)), currentPage = Math.min(page, pages)
  return <details className="calendar-section"><summary>Подготовить нагрузку из учебного плана ДГТУ</summary>
    <p>Выберите сохранённый JSON-отчёт плана. Содержимое обрабатывается в браузере; происхождение и профиль нужно проверить. Одна пара считается как два учебных часа. Подготовка строки начинает новую форму и заменяет её несохранённое содержимое.</p>
    <p><a href="/import-examples/study-plan-example.json" download>Скачать пример отчёта учебного плана (JSON)</a>. Учебный пример, не официальный план ДГТУ.</p>
    <label htmlFor="study-plan-file">Файл отчёта учебного плана</label><input id="study-plan-file" type="file" accept=".json,application/json" onChange={e => void readFile(e)} />
    {error && <p role="alert" className="error">{error}</p>}
    {plan && <><p>Источник по файлу: {plan.source.url} · SHA-256 страницы: {plan.source.sha256}. Подлинность файла автоматически не проверяется.</p>
      <p>Группы на странице: {plan.groups.map(group => group.name).join(', ') || 'не указаны'}. Профиль для группы не определяется автоматически.</p>
      <div className="workload-grid"><div><label htmlFor="study-plan-group">Группа в исходном плане</label><select id="study-plan-group" value={sourceGroupIndex} onChange={e => { setSourceGroupIndex(e.target.value); setCatalogGroup('') }}><option value="">Не выбрана</option>{plan.groups.map((group, index) => <option key={index} value={String(index)}>{group.name}{group.year ? ` · ${group.year}` : ''}{group.id ? ` · ID ${group.id}` : ''}</option>)}</select></div>
      <div><CatalogSearchPicker id="study-plan-catalog-group" label="Соответствующая группа в StudyFlow" required={false}
        options={groups} value={Number(catalogGroup)} disabled={!sourceGroup} placeholder="Найди группу или выбери позже"
        onChange={value => setCatalogGroup(value ? String(value) : '')} /></div></div>
      <p>Выберите обе группы вручную, если хотите перенести участника в форму. Совпадение профиля с группой нужно проверить отдельно.</p>
      {profiles.length > 0 && <><label htmlFor="study-plan-profile">Показать профиль</label><select id="study-plan-profile" value={profile} onChange={e => { setProfile(e.target.value); setPage(1) }}><option value="">Все профили и строки без профиля</option>{profiles.map(value => <option key={value} value={value}>{value}</option>)}</select></>}
      <label htmlFor="study-plan-search">Поиск по дисциплине, семестру или профилю</label><input id="study-plan-search" value={search} onChange={e => { setSearch(e.target.value); setPage(1) }} />
      <p role="status">Найдено строк: {rows.length} · страница {currentPage} из {pages}.</p>
      <ul className="catalog-list">{rows.slice((currentPage - 1) * 20, currentPage * 20).map((row, index) => <li className="card" key={`${row.source_row_id}-${index}`}>
        <strong>{text(row.source_values.discipline) || 'Дисциплина не указана'}</strong>
        <p>Курс: {text(row.source_values.course) || 'не указан'} · семестр: {text(row.source_values.semester) || 'не указан'} · сессия: {text(row.source_values.session) || 'не указана'}</p>
        <p>Профиль: {text(row.source_values.profile) || 'не указан'}</p>
        <div className="study-plan-hours">{hourFields.map(([field, label]) => {
          const hours = text(row.source_values[field]); const match = /^(\d+)(?:[.,]0+)?$/.exec(hours)
          const number = match ? Number(match[1]) : NaN
          const pairs = Number.isInteger(number / 2) && number >= 2 && number <= 2000 ? number / 2 : null
          return <div key={field}><p>{label}: {hours || 'не указано'} ч.{pairs !== null ? ` · ${pairs} пар` : hours ? ' · требуется проверка' : ''}</p>
            {pairs !== null && <button type="button" onClick={() => onPrepare(label, { sourceUrl: plan.source.url, sourceSha256: plan.source.sha256, sourceRowId: row.source_row_id, sourceValuesJson: JSON.stringify(row.source_values), sourceCellsJson: JSON.stringify(row.source_cells), hourField: field, sourceHours: hours, suggestedPairs: pairs, sourceGroupName: sourceGroup?.name || null, sourceGroupId: sourceGroup?.id || null, sourceAcademicYear: sourceGroup?.year || null }, catalogGroup && groups.some(group => String(group.id) === catalogGroup) ? Number(catalogGroup) : null)}>Подготовить: {label.toLocaleLowerCase('ru')}, {pairs} пар</button>}</div>
        })}</div>
      </li>)}</ul>
      {pages > 1 && <div className="actions"><button type="button" disabled={currentPage === 1} onClick={() => setPage(currentPage - 1)}>Предыдущие строки плана</button><button type="button" disabled={currentPage === pages} onClick={() => setPage(currentPage + 1)}>Следующие строки плана</button></div>}
    </>}
  </details>
}
