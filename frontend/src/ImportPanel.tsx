import { lessonKindLabel } from './lessonKind'
import { useEffect, useState } from 'react'
import type { FormEvent } from 'react'
import { api, errorMessage } from './api'
import ExcelScheduleForm from './ExcelScheduleForm'
import CatalogImportPanel from './CatalogImportPanel'
import type { Data, Session } from './CatalogPanel'
import './CompactScheduleImport.css'

type Participant = { sourceGroupId: number | null; name: string; subgroup: number }
type Lesson = { id: number; date: string; startsAt: string; endsAt: string; subjectLabel: string; subject: string; kind: string; teacher: string; room: string; weekTypeId: number; weekTypeName: string | null; lessonNumber: number; isReplacement: boolean; participants: Participant[]; sourceIndices: number[]; sourceRowIds: number[]; source?: Record<string, unknown>; externalSubjectKey?: string | null; assignedTeacherId?: number | null; assignedRoomId?: number | null }
type Mapping = { key: string; kind: keyof Data; label: string; catalogId: number | null; status: string; candidates: number[] }
type Candidate = { key: string; lessonIds: number[]; date: string; subject: string; groups: string[] }
type Report = { sourceRows: number; lessons: number; groups: number; emptyGroups: number; subgroupRows: number; replacements: number; unmapped: number; ambiguous: number; conflictCount: number; conflictScanIncomplete: boolean; issuesTruncated: boolean; mappings: Mapping[]; streamCandidates: Candidate[]; issues: { code: string; message: string; lessonIds: number[] }[]; warnings: string[] }
type Summary = { id: string; name: string; state: string; version: number }
type Block = { id: string; key: string; date: string; startsAt: string; endsAt: string; reason: string }
type Slot = { startsAt: string; endsAt: string }
type Calculation = { id: string; sourceVersion: number; placed: Lesson[]; unplaced: { id: number; reason: string }[]; notice: string }
type View = Summary & { validationWarnings?: string[]; removedLessons: number; hash: string; metadata: { academicYear: string | null; sourceFormat?: string; sourceFile?: string; sourceSheet?: string; referenceCounts?: Record<string, number>; dateRange: { from: string | null; to: string | null } }; groups: { id: number; name: string }[]; report: Report; availability: Block[]; workload: { notice: string; invalidTimes: number; teachers: { teacher: string; subject: string; kind: string; lessons: number; minutes: number }[]; groups: { group: string; subgroup: number; lessons: number; minutes: number }[] } }
type Page = { version: number; total: number; lessons: Lesson[] }
type PublishedLesson = { day: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; kind?: string; weekType?: string; replacementStatus?: string; participants?: { group: string; subgroup: number }[] }
type PublicationPlan = { id: string; sourceVersion: number; baseRevision: number; added: number; changed: number; removed: number; unchanged: number; preservedLiveEdits?: number; changesTruncated: boolean; lessonIds: number[] | null; notice: string; changes: { action: string; before: PublishedLesson | null; after: PublishedLesson | null }[] }
function describePublication(l: PublishedLesson | null) { return l ? `${l.day} ${l.startsAt}–${l.endsAt} · ${l.subject || 'Дисциплина не указана'} · ${l.teacher || 'Преподаватель не указан'} · ${l.room || 'Аудитория не указана'} · ${lessonKindLabel(l.kind, l.subject)} · ${l.weekType ?? ''}${l.replacementStatus === 'cancelled' ? ' · отменено' : ''} · ${l.participants?.map(p => `${p.group}${p.subgroup ? ` п/г ${p.subgroup}` : ''}`).join(', ') ?? ''}` : '—' }
const kinds: Record<string, string> = { groups: 'Группы', teachers: 'Преподаватели', subjects: 'Дисциплины', rooms: 'Аудитории' }
const statuses: Record<string, string> = { matched: 'Точное совпадение', manual: 'Выбрано вручную', unmapped: 'Не сопоставлено', ambiguous: 'Несколько совпадений', missing: 'Запись удалена' }

function download(blob: Blob, filename: string) {
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a'); link.href = url; link.download = filename; link.click()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}
export default function ImportPanel({ session, data, onCatalogApplied }: { session: Session; data: Data; onCatalogApplied: () => void }) {
  const [list, setList] = useState<Summary[]>([])
  const [view, setView] = useState<View | null>(null)
  const [folderFiles, setFolderFiles] = useState<File[]>([])
  const [name, setName] = useState('')
  const [page, setPage] = useState(1)
  const [group, setGroup] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [rows, setRows] = useState<Page | null>(null)
  const [search, setSearch] = useState('')
  const [mappingPage, setMappingPage] = useState(1)
  const [candidatePage, setCandidatePage] = useState(1)
  const [selected, setSelected] = useState<string[]>([])
  const [removed, setRemoved] = useState(false)
  const [publicationSelection, setPublicationSelection] = useState<number[]>([])
  const [editingVersion, setEditingVersion] = useState(0)
  const [removing, setRemoving] = useState<{ lesson: Lesson; version: number } | null>(null)
  const [editing, setEditing] = useState<Lesson | null>(null)
  const [teacherId, setTeacherId] = useState<number | null>(null)
  const [roomId, setRoomId] = useState<number | null>(null)
  const [teacherSearch, setTeacherSearch] = useState('')
  const [roomSearch, setRoomSearch] = useState('')
  const [block, setBlock] = useState<Omit<Block, 'id'>>({ key: '', date: '', startsAt: '09:00', endsAt: '10:30', reason: '' })
  const [slots, setSlots] = useState<Slot[]>([{ startsAt: '08:30', endsAt: '10:05' }, { startsAt: '10:15', endsAt: '11:50' }, { startsAt: '12:00', endsAt: '13:35' }])
  const [calculation, setCalculation] = useState<Calculation | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [publication, setPublication] = useState<PublicationPlan | null>(null)
  const [acknowledged, setAcknowledged] = useState(false)
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    api<Summary[]>('/api/planning/imports', { signal: controller.signal }, session.token).then(setList)
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)) })
    return () => controller.abort()
  }, [session.token])
  useEffect(() => {
    if (!view) return
    const controller = new AbortController()
    const query = new URLSearchParams({ group, from, to, page: String(page), removed: String(removed) })
    api<Page>(`/api/planning/imports/${view.id}/lessons?${query}`, { signal: controller.signal }, session.token)
      .then(result => {
        setRows(result)
        const lastPage = Math.max(1, Math.ceil(result.total / 100))
        if (page > lastPage) setPage(lastPage)
      })
      .catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setRows({ version: view.version, total: 0, lessons: [] }) } })
    return () => controller.abort()
  }, [view, group, from, to, page, removed, session.token])
  function show(result: View) { setView(result); setRows(null); setName(result.name); setSelected([]); setEditing(null); setRemoving(null); setCalculation(null); setPublication(null); setAcknowledged(false) }
  const loadingRows = !!view && rows === null
  async function action(work: () => Promise<View>, success: string, lessonId?: number) {
    setBusy(true); setError(''); setMessage('')
    try { show(await work()); setPublicationSelection(old => lessonId === undefined ? [] : [...new Set([...old, lessonId])]); setMessage(success); setList(await api<Summary[]>('/api/planning/imports', {}, session.token)) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  function open(id: string) {
    setRemoved(false); setGroup(''); setFrom(''); setTo(''); setPage(1); setMappingPage(1); setCandidatePage(1)
    void action(() => api<View>(`/api/planning/imports/${id}`, {}, session.token), 'Отчёт пересчитан по текущим справочникам.')
  }
  function previewJson(event: FormEvent) {
    event.preventDefault()
    if (!folderFiles.length) return
    if (folderFiles.length > 2000 || folderFiles.reduce((sum, f) => sum + f.size, 0) > 128 * 1024 * 1024) { setError('Папка должна содержать до 2000 файлов и занимать до 128 МиБ.'); return }
    const body = new FormData()
    for (const f of folderFiles) body.append('files', f, f.webkitRelativePath.split('/').slice(1).join('/') || f.name)
    setGroup(''); setFrom(''); setTo(''); setPage(1); setMappingPage(1); setCandidatePage(1)
    void action(() => api<View>('/api/planning/imports/json/preview', { method: 'POST', body }, session.token), 'JSON проверены. Просмотрите сопоставления и подтвердите отдельный черновик. Расписание не опубликовано.')
  }
  function previewExcel(body: FormData) {
    setRemoved(false); setGroup(''); setFrom(''); setTo(''); setPage(1); setMappingPage(1); setCandidatePage(1)
    void action(() => api<View>('/api/planning/imports/excel/preview', { method: 'POST', body }, session.token),
      'Расписание из Excel проверено. Просмотрите сопоставления и подтвердите отдельный черновик.')
  }
  const isExcel = view?.metadata.sourceFormat === 'excel-schedule'
  const subjectKey = editing?.externalSubjectKey ? `subjects:source:${editing.externalSubjectKey}` : `subjects:${editing?.subject}`
  const subjectId = view?.report.mappings.find(m => m.key === subjectKey && m.status !== 'missing')?.catalogId
  const allowedTeachers = subjectId ? data.teachers.filter(t => t.subjectIds.includes(subjectId)) : []
  const findResources = (items: { id: number; name: string }[], text: string) => text.trim() ? items.filter(e => e.name.toLocaleLowerCase('ru').includes(text.trim().toLocaleLowerCase('ru'))).slice(0, 10) : []
  const mappings = view?.report.mappings.filter(m => `${kinds[m.kind]} ${m.label} ${statuses[m.status]}`.toLocaleLowerCase('ru').includes(search.toLocaleLowerCase('ru'))) ?? []
  function saveLesson(event: FormEvent) {
    event.preventDefault()
    if (!editing || !view) return
    void action(() => api<View>(`/api/planning/imports/${view.id}/lessons/${editing.id}`, { method: 'PUT', body: JSON.stringify({ ...editing, version: editingVersion, teacherId, roomId }) }, session.token), 'Занятие изменено в отдельном черновике и выбрано для публикации. Исходный архив сохранён.', editing.id)
  }
  function selectLesson(id: number, checked: boolean) {
    setPublication(null); setAcknowledged(false)
    setPublicationSelection(old => checked ? [...new Set([...old, id])] : old.filter(x => x !== id))
  }
  function removeLesson() {
    if (!view || !removing) return
    const { lesson, version } = removing
    void action(() => api<View>(`/api/planning/imports/${view.id}/lessons/${lesson.id}?version=${version}`, { method: 'DELETE' }, session.token),
      'Занятие удалено из черновика и выбрано для публикации удаления. Его можно восстановить; публичное расписание пока не изменилось.', lesson.id)
  }
  function restoreLesson(lesson: Lesson) {
    if (!view || !rows) return
    void action(() => api<View>(`/api/planning/imports/${view.id}/lessons/${lesson.id}/restore`, { method: 'PUT', body: JSON.stringify({ version: rows.version }) }, session.token),
      'Занятие восстановлено в черновике и выбрано для публикации. Публичное расписание пока не изменилось.', lesson.id)
  }
  async function archive() {
    if (!view) return
    setBusy(true); setError('')
    try {
      const response = await fetch(`/api/planning/imports/${view.id}/archive`, { headers: { Authorization: `Bearer ${session.token}` } })
      if (!response.ok) throw new Error('Не удалось скачать исходный архив. Проверьте сеанс и повторите.')
      download(await response.blob(), `StudyFlow-source-${view.id}.zip`)
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function calculate() {
    if (!view) return
    setBusy(true); setError(''); setCalculation(null); setMessage('')
    try { setCalculation(await api<Calculation>(`/api/planning/imports/${view.id}/calculate`, { method: 'POST', body: JSON.stringify({ version: view.version, slots }) }, session.token)); setMessage('Расчёт сохранён отдельно. Просмотрите результат перед применением.') }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function previewPublication(selectionOnly = false) {
    if (!view) return
    setBusy(true); setError(''); setMessage(''); setPublication(null); setAcknowledged(false)
    try { setPublication(await api<PublicationPlan>(`/api/planning/imports/${view.id}/publication-preview`, { method: 'POST', body: JSON.stringify({ version: view.version, ...(selectionOnly ? { lessonIds: publicationSelection } : {}) }) }, session.token)) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function confirmPublication() {
    if (!view || !publication || !acknowledged) return
    setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<{ revision: number; message: string }>(`/api/planning/imports/${view.id}/publication-plans/${publication.id}/confirm`, { method: 'POST', body: JSON.stringify({ acknowledgeSourceWarnings: acknowledged }) }, session.token)
      setMessage(`${result.message} Версия №${result.revision}. Обновите расписание в соседнем окне.`); setPublication(null); setAcknowledged(false); setPublicationSelection([])
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  return <details className="card import-panel schedule-import" id="schedule-import">
    <summary><strong>Импорт и экспорт</strong></summary>
    <div className="schedule-import__body">
    <p>Загрузите готовое расписание или справочники. Импорт не публикуется без подтверждения.</p>
    {error && <p role="alert" className="error">{error}</p>}
    <p role="status">{busy ? 'Обрабатываем архив или черновик…' : message}</p>
    {canEdit && <div className="import-sources" aria-label="Формат расписания">
      <ExcelScheduleForm token={session.token} busy={busy} onPreview={previewExcel} />
      <details className="card import-source">
        <summary>Загрузить расписание из JSON</summary>
        <form onSubmit={previewJson}>
        <p>Если у вас готовая выгрузка, выберите папку целиком, не отдельные файлы.</p>
        <p><a href="/import-examples/schedule-json-example.zip" download>Скачать пример папки JSON (ZIP)</a>. Распакуйте архив и выберите папку <code>schedule-json-example</code>, не ZIP. В примере одна вымышленная пара.</p>
        <label>Папка снимка JSON 0.1<input aria-label="Папка снимка JSON 0.1" type="file" multiple ref={input => { input?.setAttribute('webkitdirectory', '') }} disabled={busy} onChange={e => setFolderFiles(Array.from(e.target.files ?? []))} /></label>
        <p>Выбрано файлов: {folderFiles.length}.</p>
        <button type="submit" disabled={busy || !folderFiles.length}>Предварительный просмотр JSON</button>
        <details><summary>Что должно быть в папке</summary><p>manifest.json, справочники, lessons.json, sources.json, collection-report.json и raw.</p></details>
        </form>
      </details>
    </div>}
    {canEdit && <CatalogImportPanel key={view?.id ?? 'standalone'} session={session} data={data} sourceDraftId={view?.id} sourceNamespace={isExcel ? 'excel' : 'dgtu'} onApplied={() => { onCatalogApplied(); if (view) open(view.id) }} />}
    <label>Сохранённые импорты<select aria-label="Сохранённые импорты" value={view?.id ?? ''} disabled={busy} onChange={e => { if (e.target.value) open(e.target.value) }}>
      <option value="">Выберите импорт</option>{list.map(item => <option key={item.id} value={item.id}>{item.name} · {item.state === 'draft' ? 'Черновик' : 'Предпросмотр'}</option>)}
    </select></label>
    {view && <>
      <h4>{view.name} · {view.state === 'draft' ? 'Отдельный черновик' : 'Предварительный просмотр'}</h4>
      <p>{isExcel ? [view.metadata.sourceFile, view.metadata.sourceSheet].filter(Boolean).join(" · ") : `Учебный год ${view.metadata.academicYear}`} · {view.metadata.dateRange.from ?? 'Дата не указана'}–{view.metadata.dateRange.to ?? 'Дата не указана'}</p>
      {view.metadata.referenceCounts && <p>Исходные справочники: групп {view.metadata.referenceCounts.groups}, преподавателей {view.metadata.referenceCounts.teachers}, дисциплин {view.metadata.referenceCounts.subjects}, аудиторий {view.metadata.referenceCounts.rooms}. Полные исходные поля сохранены в наборе; справочники Catalog заполняются отдельно.</p>}
      <p>Исходных строк: {view.report.sourceRows}; занятий: {view.report.lessons}; групп: {view.report.groups}; пустых групп: {view.report.emptyGroups}; строк с подгруппами: {view.report.subgroupRows}; замен: {view.report.replacements}.</p>
      <p>Не сопоставлено: {view.report.unmapped}; неоднозначных сопоставлений: {view.report.ambiguous}; пересечений: {view.report.conflictCount}; кандидатов на общие пары: {view.report.streamCandidates.length}.</p>
      {view.report.conflictScanIncomplete && <p role="alert" className="error">Проверка пересечений ограничена после 1 000 000 сравнений. Число найденных пересечений и их счётчики неполные; требуется проверка этого чрезмерно плотного набора.</p>}
      <ul>{view.report.warnings.map(w => <li key={w}>{w}</li>)}</ul>
      <div className="actions">
        <button disabled={busy} onClick={() => open(view.id)}>Обновить отчёт импорта</button>
      </div>
      <details className="schedule-import__downloads"><summary>Экспорт выбранного импорта</summary>
        <div className="actions">
          <button disabled={busy} onClick={() => download(new Blob([JSON.stringify(view, null, 2)], { type: 'application/json' }), `StudyFlow-report-${view.id}.json`)}>Скачать отчёт сопоставления</button>
          <button disabled={busy} onClick={() => void archive()}>Скачать исходные файлы</button>
        </div>
      </details>
      {canEdit && view.state === 'preview' && <form onSubmit={e => { e.preventDefault(); void action(() => api<View>(`/api/planning/imports/${view.id}/confirm`, { method: 'POST', body: JSON.stringify({ version: view.version, name, streamKeys: selected }) }, session.token), 'Создан отдельный черновик. Расписание не опубликовано.') }}>
        <label>Название импортированного черновика<input value={name} maxLength={150} required disabled={busy} onChange={e => setName(e.target.value)} /></label>
        <p>Несопоставленные строки сохранятся. {isExcel ? 'Общие пары уже сгруппированы по кодам Excel.' : 'Только отмеченные ниже кандидаты будут объединены в общие занятия.'}</p>
        <button disabled={busy} type="submit">Подтвердить импорт в отдельный черновик</button>
      </form>}
      {canEdit && view.state === 'draft' && <section aria-label="Публикация импортированного снимка">
        <h4>Публикация импортированного снимка</h4>
        <p>Выберите отдельные занятия для публикации или просмотрите изменения всего черновика. Невыбранные опубликованные занятия сохраняются. Другой импорт считается отдельным черновиком: публикация второго снимка тех же групп может добавить дубликаты.</p>
        <p>{isExcel ? 'Связь общих пар взята из кодов Excel.' : 'Общие пары объединяются только после вашего подтверждения кандидатов. Необъединённые строки сохраняются как в источнике.'}</p>
        <a href="/" target="_blank" rel="noopener noreferrer">Открыть опубликованное расписание в новом окне</a>
        <p>Выбрано для публикации: {publicationSelection.length}. Выбор сохраняется при смене фильтров и страниц. Изменённая или удалённая пара выбирается автоматически.</p>
        <div className="actions">
          <button disabled={busy || publicationSelection.length === 0} onClick={() => void previewPublication(true)}>Посмотреть изменения выбранных занятий</button>
          <button disabled={busy || publicationSelection.length === 0} onClick={() => { setPublicationSelection([]); setPublication(null); setAcknowledged(false) }}>Снять выбор публикации</button>
          <button disabled={busy} onClick={() => void previewPublication()}>Посмотреть изменения всего черновика</button>
        </div>
        {publication && <>
          <p>{publication.lessonIds ? `Только выбранные занятия: ${publication.lessonIds.length}.` : 'Все занятия этого черновика.'} Черновик №{publication.sourceVersion}; опубликованная версия №{publication.baseRevision}. Добавлено: {publication.added}; изменено: {publication.changed}; удалено: {publication.removed}; без изменений: {publication.unchanged}.</p>
          <p role="alert" className="error">{publication.notice}</p>
          {!!publication.preservedLiveEdits && <p role="note">Сохранены прямые изменения. Количество пар — {publication.preservedLiveEdits}. Редактировать и восстанавливать их можно в рабочем расписании.</p>}
          <details><summary>Изменения занятий{publication.changesTruncated ? ' (первые 100)' : ''}</summary>
            <ul>{publication.changes.map((c, i) => <li key={i}><strong>{({ added: 'Добавление', changed: 'Изменение', removed: 'Удаление' } as Record<string, string>)[c.action]}</strong><p>Было: {describePublication(c.before)}</p><p>Будет: {describePublication(c.after)}</p></li>)}</ul>
          </details>
          <label><input type="checkbox" checked={acknowledged} disabled={busy} onChange={e => setAcknowledged(e.target.checked)} />Я проверил изменения и понимаю, что ограничения этого снимка не подтверждены.</label>
          <button disabled={busy || !acknowledged || publication.added + publication.changed + publication.removed === 0} onClick={() => void confirmPublication()}>Подтвердить публикацию снимка</button>
        </>}
      </section>}
      <details><summary>Сопоставление со справочниками ({view.report.mappings.length})</summary>
        <label>Поиск сопоставления<input value={search} onChange={e => { setSearch(e.target.value); setMappingPage(1) }} /></label>
        <p>Совпадение по полному названию — предложение. Проверьте его, особенно при смешении учебных годов.</p>
        <ul className="catalog-list">{mappings.slice((mappingPage - 1) * 25, mappingPage * 25).map(m => <li key={m.key}>
          <label>{kinds[m.kind]}: {m.label || 'Без названия'} · {statuses[m.status]}<select value={m.catalogId ?? ''} disabled={busy || !canEdit || (m.key.startsWith('teachers:catalog:') || m.key.startsWith('rooms:catalog:'))} onChange={e => void action(() => api<View>(`/api/planning/imports/${view.id}/mapping`, { method: 'PUT', body: JSON.stringify({ version: view.version, key: m.key, catalogId: e.target.value ? Number(e.target.value) : null }) }, session.token), 'Сопоставление сохранено.')}>
            <option value="">Не сопоставлено</option>{data[m.kind].map(item => <option key={item.id} value={item.id}>{item.name} · №{item.id}</option>)}
          </select></label>
        </li>)}</ul>
        <button disabled={mappingPage === 1 || busy} onClick={() => setMappingPage(p => p - 1)}>Предыдущие сопоставления</button>
        <span> Страница {mappingPage} из {Math.max(1, Math.ceil(mappings.length / 25))} </span>
        <button disabled={mappingPage * 25 >= mappings.length || busy} onClick={() => setMappingPage(p => p + 1)}>Следующие сопоставления</button>
      </details>
      <details><summary>Общие пары: требуется подтверждение ({view.report.streamCandidates.length})</summary>
        <p>Одинаковые дата, время и ресурсы при разных исходных кодах ещё не доказывают поток. Отмечайте пары только после проверки. Явно связанные исходными кодами строки уже объединены.</p>
        {view.report.streamCandidates.slice((candidatePage - 1) * 25, candidatePage * 25).map(c => <label key={c.key} className="card"><input type="checkbox" disabled={busy || !canEdit} checked={selected.includes(c.key)} onChange={e => setSelected(old => e.target.checked ? [...old, c.key] : old.filter(x => x !== c.key))} />{c.date} · {c.subject} · {c.groups.join(', ')} · занятия №{c.lessonIds.join(', ')}</label>)}
        <button disabled={candidatePage === 1 || busy} onClick={() => setCandidatePage(p => p - 1)}>Предыдущие общие пары</button>
        <span> Страница {candidatePage} из {Math.max(1, Math.ceil(view.report.streamCandidates.length / 25))} </span>
        <button disabled={candidatePage * 25 >= view.report.streamCandidates.length || busy} onClick={() => setCandidatePage(p => p + 1)}>Следующие общие пары</button>
        {canEdit && view.state === 'draft' && <button disabled={busy || selected.length === 0} onClick={() => void action(() => api<View>(`/api/planning/imports/${view.id}/merge`, { method: 'POST', body: JSON.stringify({ version: view.version, streamKeys: selected }) }, session.token), 'Подтверждённые общие пары объединены; исходные строки сохранены.')}>Объединить выбранные общие пары ({selected.length})</button>}
      </details>
      <details><summary>Замечания и пересечения ({view.report.issues.length}{view.report.issuesTruncated ? ', список ограничен' : ''})</summary>
        <p>Показаны первые 100 примеров. Отчёт сохраняет до 200 примеров каждого вида. Счётчики полные, если выше нет предупреждения об ограничении проверки пересечений. Неизвестные ресурсы и данные не означают отсутствие конфликтов.</p>
        <ul>{view.report.issues.slice(0, 100).map((issue, i) => <li key={i}>№{issue.lessonIds.join(', ')}: {issue.message}</li>)}</ul>
      </details>
      <details><summary>Объём занятий в снимке и доступность</summary>
        <p>{view.workload.notice}</p>
        <p>Строк с некорректным временем, исключённых из суммы: {view.workload.invalidTimes}.</p>
        <h4>Преподаватели: первые 100 строк</h4><ul>{view.workload.teachers.slice(0, 100).map((w, i) => <li key={i}>{w.teacher || 'Не указан'} · {w.subject || 'Не указана'} · {lessonKindLabel(w.kind, w.subject)}: {w.lessons} занятий, {w.minutes} минут</li>)}</ul>
        <h4>Группы: первые 100 строк</h4><ul>{view.workload.groups.slice(0, 100).map((w, i) => <li key={i}>{w.group}{w.subgroup ? ` п/г ${w.subgroup}` : ''}: {w.lessons} занятий, {w.minutes} минут</li>)}</ul>
        <p>Полные таблицы входят в скачиваемый отчёт.</p>
        <h4>Недоступность преподавателей и аудиторий</h4>
        <ul>{view.availability.map(b => <li key={b.id}>{view.report.mappings.find(m => m.key === b.key)?.label} · {b.date} · {b.startsAt}–{b.endsAt} · {b.reason}{canEdit && <button disabled={busy} onClick={() => void action(() => api<View>(`/api/planning/imports/${view.id}/availability`, { method: 'PUT', body: JSON.stringify({ version: view.version, blocks: view.availability.filter(x => x.id !== b.id) }) }, session.token), 'Ограничение доступности удалено.')}>Удалить ограничение {b.reason}</button>}</li>)}</ul>
        {canEdit && view.state === 'draft' && <form onSubmit={e => { e.preventDefault(); void action(() => api<View>(`/api/planning/imports/${view.id}/availability`, { method: 'PUT', body: JSON.stringify({ version: view.version, blocks: [...view.availability, { ...block, id: crypto.randomUUID() }] }) }, session.token), 'Ограничение доступности сохранено.') }}>
          <label>Ресурс ограничения<select aria-label="Ресурс ограничения" required value={block.key} disabled={busy} onChange={e => setBlock({ ...block, key: e.target.value })}><option value="">Выберите ресурс</option>{view.report.mappings.filter(m => m.kind === 'teachers' || m.kind === 'rooms').map(m => <option key={m.key} value={m.key}>{kinds[m.kind]}: {m.label || 'Без названия'} · {m.key}</option>)}</select></label>
          <label>Дата недоступности<input type="date" required value={block.date} onChange={e => setBlock({ ...block, date: e.target.value })} /></label>
          <label>Начало недоступности<input type="time" required value={block.startsAt} onChange={e => setBlock({ ...block, startsAt: e.target.value })} /></label>
          <label>Окончание недоступности<input type="time" required value={block.endsAt} onChange={e => setBlock({ ...block, endsAt: e.target.value })} /></label>
          <label>Причина недоступности<input required maxLength={300} value={block.reason} onChange={e => setBlock({ ...block, reason: e.target.value })} /></label>
          <button type="submit" disabled={busy}>Добавить ограничение доступности</button>
        </form>}
      </details>
      {view.state === 'draft' && <details><summary>Автоматическая расстановка: базовый алгоритм</summary>
        <p>Расчёт меняет время в пределах исходной даты. Задайте разрешённые интервалы сами: это не глобальные звонки ДГТУ. Требуются сопоставления и данные Catalog о вместимости и квалификации. Результат не публикуется. Годовая нагрузка, оборудование и оптимизация пока не входят в расчёт.</p>
        {slots.map((slot, i) => <fieldset key={i}><legend>Интервал расчёта {i + 1}</legend><label>Начало интервала {i + 1}<input type="time" value={slot.startsAt} disabled={busy || !canEdit} onChange={e => setSlots(old => old.map((s, j) => j === i ? { ...s, startsAt: e.target.value } : s))} /></label><label>Окончание интервала {i + 1}<input type="time" value={slot.endsAt} disabled={busy || !canEdit} onChange={e => setSlots(old => old.map((s, j) => j === i ? { ...s, endsAt: e.target.value } : s))} /></label>{canEdit && <button disabled={busy || slots.length === 1} onClick={() => setSlots(old => old.filter((_, j) => j !== i))}>Удалить интервал {i + 1}</button>}</fieldset>)}
        {canEdit && <div className="actions"><button disabled={busy || slots.length >= 20} onClick={() => setSlots(old => [...old, { startsAt: '14:15', endsAt: '15:50' }])}>Добавить интервал расчёта</button><button disabled={busy} onClick={() => void calculate()}>Рассчитать расстановку</button></div>}
        {calculation && <>
          <p role="status">Размещено: {calculation.placed.length}; не размещено: {calculation.unplaced.length}.</p><p>{calculation.notice}</p>
          <ul>{calculation.unplaced.slice(0, 100).map(x => <li key={x.id}>№{x.id}: {x.reason}</li>)}</ul>
          <ul>{calculation.placed.slice(0, 100).map(x => <li key={x.id}>№{x.id}: {x.date} · {x.startsAt}–{x.endsAt} · {x.subject}</li>)}</ul>
          <button onClick={() => download(new Blob([JSON.stringify(calculation, null, 2)], { type: 'application/json' }), `StudyFlow-calculation-${calculation.id}.json`)}>Скачать результат расчёта</button>
          <p>Перед применением проверяется общая занятость. При конфликте весь черновик останется прежним.</p>
          {canEdit && <button disabled={busy || calculation.unplaced.length > 0} onClick={() => void action(() => api<View>(`/api/planning/imports/${view.id}/calculations/${calculation.id}/apply`, { method: 'POST' }, session.token), 'Расчёт применён к отдельному черновику. Расписание не опубликовано.')}>Применить весь расчёт к черновику</button>}
        </>}
      </details>}
      <h4>Занятия импортированного черновика</h4>
      <p>Удалено из черновика: {view.removedLessons ?? 0}. При восстановлении проверяется занятость и доступность. До подтверждения публикации расписание остаётся прежним.</p>
      <label><input type="checkbox" checked={removed} disabled={busy} onChange={e => { setRows(null); setRemoved(e.target.checked); setPage(1); setEditing(null); setRemoving(null) }} />Показать удалённые занятия</label>
      {canEdit && view.state === 'draft' && <button disabled={busy || loadingRows || !rows?.lessons.length} onClick={() => {
        setPublication(null); setAcknowledged(false)
        setPublicationSelection(old => [...new Set([...old, ...(rows?.lessons.map(l => l.id) ?? [])])])
      }}>Выбрать страницу для публикации</button>}
      <label>Группа в импорте<select aria-label="Группа в импорте" value={group} onChange={e => { setRows(null); setGroup(e.target.value); setPage(1) }}><option value="">Все группы</option>{view.groups.map(g => <option key={g.id} value={g.name}>{g.name}</option>)}</select></label>
      <label>Импорт: с даты<input type="date" value={from} onChange={e => { setRows(null); setFrom(e.target.value); setPage(1) }} /></label>
      <label>Импорт: по дату<input type="date" value={to} onChange={e => { setRows(null); setTo(e.target.value); setPage(1) }} /></label>
      <p role="status">{loadingRows ? 'Загружаем занятия импорта…' : `Найдено занятий: ${rows?.total ?? 0}`}</p>
      {removing && <section className="card" aria-label="Подтверждение удаления занятия">
        <h4>Удаление импортированного занятия №{removing.lesson.id}</h4>
        <p>{removing.lesson.date} · {removing.lesson.startsAt}–{removing.lesson.endsAt} · {removing.lesson.subject} · {removing.lesson.participants.map(p => p.name).join(', ')}</p>
        <p>Удаляется вся пара, включая всех участников общей пары. Исходные файлы сохраняются. Занятие можно восстановить; публичное удаление требует отдельной публикации.</p>
        <button disabled={busy} onClick={removeLesson}>Подтвердить удаление из черновика</button>
        <button disabled={busy} onClick={() => setRemoving(null)}>Отменить удаление из черновика</button>
      </section>}
      {view.validationWarnings?.map(w => <p role="note" key={w}>{w}</p>)}
      {editing && <form onSubmit={saveLesson} className="card">
        <h4>Изменение импортированного занятия №{editing.id}</h4>
        <label>Дата импортированного занятия<input type="date" required value={editing.date} onChange={e => setEditing({ ...editing, date: e.target.value })} /></label>
        <label>Начало импортированного занятия<input type="time" required value={editing.startsAt} onChange={e => setEditing({ ...editing, startsAt: e.target.value })} /></label>
        <label>Окончание импортированного занятия<input type="time" required value={editing.endsAt} onChange={e => setEditing({ ...editing, endsAt: e.target.value })} /></label>
        <label>Вид импортированного занятия<input required maxLength={100} value={editing.kind} onChange={e => setEditing({ ...editing, kind: e.target.value })} /></label>
        <p>Дисциплина: {editing.subject}</p>
        <p>Преподаватель: {teacherId ? data.teachers.find(t => t.id === teacherId)?.name ?? 'Запись удалена' : editing.teacher || 'Не указан'}</p>
        <label>Найти преподавателя для импортированной пары<input type="search" value={teacherSearch} disabled={!subjectId || busy} onChange={e => setTeacherSearch(e.target.value)} /></label>
        {!subjectId && <p>Сначала сопоставьте дисциплину со справочником.</p>}
        {teacherSearch.trim() && <ul aria-label="Преподаватели дисциплины">{findResources(allowedTeachers, teacherSearch).map(t => <li key={t.id}><button type="button" disabled={busy} onClick={() => { setTeacherId(t.id); setTeacherSearch('') }}>Назначить преподавателя {t.name}</button></li>)}</ul>}
        {teacherSearch.trim() && !findResources(allowedTeachers, teacherSearch).length && <p>Подходящих закреплённых преподавателей не найдено.</p>}
        <p>Аудитория: {roomId ? data.rooms.find(r => r.id === roomId)?.name ?? 'Запись удалена' : editing.room || 'Не указана'}</p>
        <label>Найти аудиторию для импортированной пары<input type="search" value={roomSearch} disabled={busy} onChange={e => setRoomSearch(e.target.value)} /></label>
        {roomSearch.trim() && <ul aria-label="Аудитории для назначения">{findResources(data.rooms, roomSearch).map(r => <li key={r.id}><button type="button" disabled={busy} onClick={() => { setRoomId(r.id); setRoomSearch('') }}>Назначить аудиторию {r.name}</button></li>)}</ul>}
        {roomSearch.trim() && !findResources(data.rooms, roomSearch).length && <p>Аудитории не найдены.</p>}
        <p>Смена ресурсов относится только к этой паре. Публикация выполняется отдельно.</p>
        <p role="note">Занятость проверяется по черновикам и опубликованному расписанию. Требования оснащения пока не проверяются.</p>
        {editing.participants.map((p, i) => <label key={i}>Подгруппа {p.name} (0 — вся группа)<input type="number" min={0} required value={p.subgroup} onChange={e => setEditing({ ...editing, participants: editing.participants.map((q, j) => j === i ? { ...q, subgroup: Number(e.target.value) } : q) })} /></label>)}
        <button disabled={busy} type="submit">Сохранить импортированное занятие</button><button disabled={busy} type="button" onClick={() => setEditing(null)}>Отменить изменение импортированного занятия</button>
      </form>}
      <ul className="catalog-list">{rows?.lessons.map(l => <li key={l.id} className="card">
        {canEdit && view.state === 'draft' && <label><input type="checkbox" checked={publicationSelection.includes(l.id)} disabled={busy} onChange={e => selectLesson(l.id, e.target.checked)} />Выбрать для публикации занятие №{l.id}</label>}
        {removed && <p>Удалено из черновика</p>}
        <h4>№{l.id}: {l.subject} · {lessonKindLabel(l.kind, l.subject)}</h4>
        <p>{l.date} · {l.startsAt}–{l.endsAt} · пара {l.lessonNumber} · {l.weekTypeName ?? `Неизвестный тип недели №${l.weekTypeId}`}{l.isReplacement ? ' · Замена' : ''}</p>
        <p>{l.participants.map(p => `${p.name}${p.subgroup ? ` п/г ${p.subgroup}` : ''}`).join(', ')} · {l.teacher || 'Преподаватель не указан'} · {l.room || 'Аудитория не указана'}</p>
        <details><summary>Сведения источника занятия №{l.id}</summary><p>{l.subjectLabel}</p><p>Индексы исходных записей: {l.sourceIndices.join(', ')}. Полные исходные файлы доступны в сохранённом наборе.</p>{l.source ? <pre style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{JSON.stringify(l.source, null, 2)}</pre> : <p>Исходные коды: {l.sourceRowIds.join(', ')}.</p>}</details>
        {canEdit && view.state === 'draft' && (removed
          ? <button disabled={busy} onClick={() => restoreLesson(l)}>Восстановить импортированное занятие №{l.id}</button>
          : <div className="actions">
            <button disabled={busy} onClick={() => { setRemoving(null); setEditing(l); setEditingVersion(rows!.version); setTeacherId(l.assignedTeacherId ?? null); setRoomId(l.assignedRoomId ?? null); setTeacherSearch(''); setRoomSearch('') }}>Изменить импортированное занятие №{l.id}</button>
            <button disabled={busy} onClick={() => { setEditing(null); setRemoving({ lesson: l, version: rows!.version }) }}>Удалить импортированное занятие №{l.id}</button>
          </div>)}
      </li>)}</ul>
      <button disabled={page === 1 || loadingRows || busy} onClick={() => { setRows(null); setPage(p => p - 1) }}>Предыдущие занятия импорта</button><span> Страница {page} </span><button disabled={!rows || page * 100 >= rows.total || loadingRows || busy} onClick={() => { setRows(null); setPage(p => p + 1) }}>Следующие занятия импорта</button>
    </>}
    </div>
  </details>
}
