import CatalogSearchPicker from './CatalogSearchPicker'
import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { api, calculationStream, errorMessage } from './api'
import type { CalculationProgress, ProgressLesson } from './api'
import type { Data, Session } from './CatalogPanel'
import BackgroundCalculationPanel from './BackgroundCalculationPanel'
import CalculationComparison from './CalculationComparison'
import type { CalculationBaseline } from './CalculationComparison'
import CalculationWeekOverview from './CalculationWeekOverview'
import CalculationResultMap from './CalculationResultMap'
import DraftDayEditor from './DraftDayEditor'
import PartialRecalculation from './PartialRecalculation'
import { UnplacedList } from './WorkloadDiagnostics'
import type { UnplacedWorkload } from './workloadPresentation'
import type { WeekSelection, WorkloadWeekCoverage } from './CalculationWeekOverview'
import { mondayOf } from './academicWeek'
import { backgroundLimits, calculationStartMode, isValidBackgroundBudget } from './calculationStartMode'

export type Calendar = { id: number; version: number; input: { name: string; from: string; to: string; slots: { weekday: number; startsAt: string; endsAt: string }[] } }
type Workload = { id: number; version: number; assignedCount: number; input: { subjectId: number; kind: string; lessonCount: number; teacherIds: number[]; participants: { groupId: number; subgroup: number }[] } }
export type Lesson = { workloadId: number; number: number; subjectId: number; kind: string; participants: { groupId: number; subgroup: number }[]; teacherId: number; roomId: number; date: string; startsAt: string; endsAt: string; weekLabel?: string | null; capacityUnchecked?: boolean; computerRoomFallback?: boolean; roomTypeMismatch?: boolean; manualMoveWarnings?: string[] | null }
export type CalculationRequest = { calendarId: number; workloadIds: number[]; spreadAcrossDays: boolean; spreadGroupDays: boolean; minimizeGroupGaps: boolean; preferEarlier: boolean; allowUnverifiedCapacity: boolean; balanceStudentDay?: boolean; allowComputerRoomFallback?: boolean }
type ResultSource = { kind: 'preview'; request: CalculationRequest } | { kind: 'background'; jobId: string; hasBaseline: boolean }
type QualityScore = { penalty: number; late: number; saturdays: number; windows: number; sixth: number; beyondSixth: number; worstDay: number }
export type Result = { fallbackReport?: { placed: number; candidatesChecked: number; elapsedMs: number; limitReached: boolean } | null; qualityReport?: { before: QualityScore; after: QualityScore; moves: number; pairedMoves?: number; candidatesChecked: number; elapsedMs: number; limitReached: boolean } | null; calculationId: string; searchMethod: 'sequential' | 'cp-sat' | 'checkpoint' | 'partitioned'; spreadAcrossDays: boolean; spreadGroupDays: boolean; minimizeGroupGaps: boolean; preferEarlier: boolean; searchReport: { attempted: boolean; limitReached: boolean; diagnostics: { earlyChecks: number; candidatesChecked: number; candidatesAccepted: number; outcome: string } | null; initialPlaced: number | null; resultPlaced: number; initialNewDays: number | null; resultNewDays: number | null; initialGroupDays: number | null; resultGroupDays: number | null; initialGaps: number | null; resultGaps: number | null; initialStartMinutes: number | null; resultStartMinutes: number | null } | null; partitionReport?: { parts: number; repairAttempts: number; repairImprovements: number; elapsedMs: number; budgetExhausted: boolean }; placed: Lesson[]; weekCoverage?: WorkloadWeekCoverage[]; unplaced: UnplacedWorkload[]; alreadyScheduled: { workloadId: number; count: number; target: number }[]; warnings: string[]; notice: string }
export type GeneratedDraft = { id: string; calendarId?: number; version: number; createdAt: string; lessons: Lesson[]; removedLessons: Lesson[] }
type Edit = { draftId: string; workloadId: number; number: number; version: number; date: string; startsAt: string; endsAt: string; teacherId: number; roomId: number }
type PublicRow = { id: number; date: string; startsAt: string; endsAt: string; subject: string; teacher: string; room: string; replacementStatus?: string | null; weekType?: string | null; participants: { group: string; subgroup: number }[] }
type PublicationException = { workloadId: number; number: number; subject: string; date: string; startsAt: string; endsAt: string; reasons: string[] }
const exceptionKey = (lesson: { workloadId: number; number: number }) => `${lesson.workloadId}:${lesson.number}`
type PublicationPlan = { draftId: string; id: string; baseRevision: number; added: number; updated: number; removed: number; preservedLiveEdits?: number; selection: { workloadId: number; number: number }[] | null; lessons: PublicRow[]; removedLessons: PublicRow[]; computerReserveApprovalCount?: number; exceptions?: PublicationException[] }
type SelectedLesson = { draftId: string; workloadId: number; number: number }
function averageStart(sum: number | null, count: number | null) {
  if (sum === null || count === null || count === 0) return 'нет занятий'
  const minutes = Math.round(sum / count)
  return `${String(Math.floor(minutes / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}`
}
export default function WorkloadCalculationPanel({ session, data, workloadRevision, onDraftChanged, onAvailabilityChanged }: {
  session: Session; data: Data; workloadRevision: number; onDraftChanged: () => void; onAvailabilityChanged: () => void
}) {
  const [calendars, setCalendars] = useState<Calendar[]>([])
  const [workloads, setWorkloads] = useState<Workload[]>([])
  const [drafts, setDrafts] = useState<GeneratedDraft[]>([])
  const [calendarId, setCalendarId] = useState(0)
  const [allowComputerRoomFallback, setAllowComputerRoomFallback] = useState(true)
  const [balanceStudentDay, setBalanceStudentDay] = useState(false)
  const [spreadAcrossDays, setSpreadAcrossDays] = useState(false)
  const [spreadGroupDays, setSpreadGroupDays] = useState(false)
  const [minimizeGroupGaps, setMinimizeGroupGaps] = useState(false)
  const [preferEarlier, setPreferEarlier] = useState(false)
  const [allowUnverifiedCapacity, setAllowUnverifiedCapacity] = useState(false)
  const [selected, setSelected] = useState<number[]>([])
  const [displayed, setDisplayed] = useState<{ result: Result; source: ResultSource; original?: CalculationBaseline } | null>(null)
  const result = displayed?.result ?? null
  const [queuedAgain, setQueuedAgain] = useState<string | null>(null)
  const [startedJobId, setStartedJobId] = useState<string | null>(null)
  const [backgroundSeconds, setBackgroundSeconds] = useState(60)
  const backgroundStartPending = useRef(false)
  const [rerunError, setRerunError] = useState('')
  const request = { calendarId, workloadIds: selected, spreadAcrossDays, spreadGroupDays, minimizeGroupGaps, preferEarlier, allowUnverifiedCapacity, balanceStudentDay, allowComputerRoomFallback }
  const [resultGroup, setResultGroup] = useState(0)
  const [mapOpenedFor, setMapOpenedFor] = useState('')
  const [resultPage, setResultPage] = useState(1)
  const [selectedResultWeek, setSelectedResultWeek] = useState<(WeekSelection & { calculationId: string }) | null>(null)
  const lessonsHeading = useRef<HTMLHeadingElement | null>(null)
  const activeWeek = selectedResultWeek && result?.calculationId === selectedResultWeek.calculationId ? selectedResultWeek : null
  const [calculationProgress, setCalculationProgress] = useState<CalculationProgress | null>(null)
  const [recentPlacements, setRecentPlacements] = useState<{ pass: number; lesson: ProgressLesson }[]>([])
  const activeCalculation = useRef<AbortController | null>(null)
  useEffect(() => () => activeCalculation.current?.abort(), [])
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [deleting, setDeleting] = useState<string | null>(null)
  const [publication, setPublication] = useState<PublicationPlan | null>(null)
  const [approvedExceptions, setApprovedExceptions] = useState<string[]>([])
  const publicationExceptions = publication?.exceptions ?? []
  const [approvedComputerReserve, setApprovedComputerReserve] = useState(false)
  const [publicationPage, setPublicationPage] = useState(1)
  const reserveCount = publication?.computerReserveApprovalCount ?? 0
  const bulkComputerReserve = reserveCount > 200 && reserveCount === publicationExceptions.length
  const allExceptionsApproved = bulkComputerReserve ? approvedComputerReserve :
    publicationExceptions.length <= 200 && publicationExceptions.every(row => approvedExceptions.includes(exceptionKey(row)))
  const publicationPageCount = Math.max(1, Math.ceil((publication?.lessons.length ?? 0) / 25))
  const [editing, setEditing] = useState<Edit | null>(null)
  const [selectedLessons, setSelectedLessons] = useState<SelectedLesson[]>([])
  const [removing, setRemoving] = useState<Edit | null>(null)
  const [refresh, setRefresh] = useState(0)
  const [workloadSearch, setWorkloadSearch] = useState('')
  const [workloadPage, setWorkloadPage] = useState(1)
  const [draftSearch, setDraftSearch] = useState('')
  const [dayEditor, setDayEditor] = useState<string | null>(null)
  const [draftPages, setDraftPages] = useState<Record<string, number>>({})
  const [removedPages, setRemovedPages] = useState<Record<string, number>>({})
  const canEdit = ['dispatcher', 'admin'].includes(session.user.role)
  useEffect(() => {
    const controller = new AbortController()
    Promise.all([api<Calendar[]>('/api/planning/calendars', { signal: controller.signal }, session.token), api<Workload[]>('/api/planning/workload', { signal: controller.signal }, session.token), api<GeneratedDraft[]>('/api/planning/generated-drafts', { signal: controller.signal }, session.token)])
      .then(([c, w, d]) => { setCalendars(c); setWorkloads(w); setDrafts(d); setLoading(false) }).catch(e => { if (!controller.signal.aborted) { setError(errorMessage(e)); setLoading(false) } })
    return () => controller.abort()
  }, [session.token, refresh, workloadRevision])
  async function calculate(parameters: CalculationRequest, keepResult = false) {
    if (!canEdit || busy || activeCalculation.current || backgroundStartPending.current) return
    const controller = new AbortController()
    activeCalculation.current = controller
    setBusy(true); setError(''); setMessage(''); setQueuedAgain(null); setRerunError('')
    if (!keepResult) setDisplayed(null)
    setRecentPlacements([]); setCalculationProgress({ phase: 'connecting' })
    try {
      const calculated = await calculationStream<Result>('/api/planning/workload-calculation/preview-stream', parameters, session.token, controller.signal, progress => {
        setCalculationProgress(progress)
        if (progress.phase === 'sequential_placed' && progress.lesson && progress.pass != null) {
          const lesson = progress.lesson, pass = progress.pass
          setRecentPlacements(previous => [...previous.slice(-3), { pass, lesson }])
        }
      })
      if (controller.signal.aborted) throw new DOMException('Расчёт отменён', 'AbortError')
      setDisplayed({ result: calculated, source: { kind: 'preview', request: parameters }, original: keepResult ? result ?? undefined : undefined })
      setResultGroup(0); setResultPage(1); setSelectedResultWeek(null); setCalculationProgress({ phase: 'complete' })
    } catch (e) {
      if (controller.signal.aborted) { setCalculationProgress({ phase: 'cancelled' }); setMessage('Расчёт отменён. Черновик и публикация не изменены.') }
      else {
        setCalculationProgress({ phase: 'failed' })
        if (keepResult) setRerunError(errorMessage(e))
        else setError(errorMessage(e))
      }
    } finally { if (activeCalculation.current === controller) activeCalculation.current = null; setBusy(false) }
  }
  async function rerun() {
    if (!canEdit || !displayed || busy || activeCalculation.current || backgroundStartPending.current) return
    const source = displayed.source
    if (source.kind === 'preview') {
      await calculate(source.request, true)
      return
    }
    setBusy(true); setError(''); setMessage(''); setQueuedAgain(null); setRerunError('')
    try {
      const { id } = await api<{ id: string }>(`/api/planning/calculation-jobs/${source.jobId}/rerun?expectedCalculationId=${displayed.result.calculationId}`, { method: 'POST' }, session.token)
      setQueuedAgain(id)
    } catch (e) { setRerunError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function apply() {
    if (!result) return
    setBusy(true); setError(''); setMessage('')
    try {
      const saved = await api<{ message: string; warnings: string[] }>(`/api/planning/workload-calculation/${result.calculationId}/apply`, { method: 'POST' }, session.token)
      setMessage([saved.message, ...saved.warnings].join(' ')); setDisplayed(null); setLoading(true); setRefresh(x => x + 1); onDraftChanged()
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function removeDraft() {
    if (!deleting) return
    setBusy(true); setError(''); setMessage('')
    try { await api(`/api/planning/generated-drafts/${deleting}`, { method: 'DELETE' }, session.token); setDeleting(null); setMessage('Черновик расчёта удалён.'); setLoading(true); setRefresh(x => x + 1); onDraftChanged() }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function previewPublication(draftId: string, selectedOnly = false) {
    setBusy(true); setError(''); setMessage(''); setPublication(null); setApprovedExceptions([]); setApprovedComputerReserve(false); setPublicationPage(1)
    const lessons = selectedLessons.filter(item => item.draftId === draftId).map(({ workloadId, number }) => ({ workloadId, number }))
    try { const plan = await api<Omit<PublicationPlan, 'draftId'>>(`/api/planning/generated-drafts/${draftId}/publication-preview${selectedOnly ? '-selected' : ''}`, { method: 'POST', ...(selectedOnly ? { body: JSON.stringify({ lessons }) } : {}) }, session.token); setPublication({ ...plan, draftId }) }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function publish() {
    if (!publication || !canEdit || busy || !allExceptionsApproved) return
    setBusy(true); setError(''); setMessage('')
    const exceptions = publicationExceptions.map(({ workloadId, number }) => ({ workloadId, number }))
    const path = `/api/planning/generated-drafts/${publication.draftId}/publication-plans/${publication.id}/confirm`
    try {
      const result = await api<{ message: string }>(path + (bulkComputerReserve ? '-computer-reserve' : exceptions.length ? '-exceptions' : ''), {
        method: 'POST',
        ...(bulkComputerReserve ? { body: JSON.stringify({ expectedCount: reserveCount }) } :
          exceptions.length ? { body: JSON.stringify({ lessons: exceptions }) } : {}),
      }, session.token)
      setMessage([result.message, ...(exceptions.length ? [`Опубликовано исключений: ${exceptions.length}.`] : [])].join(' '))
      setPublication(null); setApprovedExceptions([])
    }
    catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function saveLesson(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!editing?.teacherId || !editing.roomId) return
    setBusy(true); setError(''); setMessage('')
    try {
      const result = await api<{ warnings: string[] }>(`/api/planning/generated-drafts/${editing.draftId}/lessons/${editing.workloadId}/${editing.number}`, { method: 'PUT', body: JSON.stringify(editing) }, session.token)
      setMessage(['Занятие изменено в черновике; публикация не менялась.', ...result.warnings].join(' ')); setEditing(null); setPublication(null); setLoading(true); setRefresh(x => x + 1)
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  async function changeRemoval(item: Edit, restore: boolean) {
    setBusy(true); setError(''); setMessage('')
    const path = `/api/planning/generated-drafts/${item.draftId}/lessons/${item.workloadId}/${item.number}`
    try {
      const result = await api<{ warnings: string[] }>(restore ? `${path}/restore` : `${path}?version=${item.version}`, { method: restore ? 'PUT' : 'DELETE', ...(restore ? { body: JSON.stringify({ version: item.version }) } : {}) }, session.token)
      setMessage([restore ? 'Занятие восстановлено в черновике; публикация не менялась.' : 'Занятие удалено из черновика; публикация не менялась.', ...result.warnings].join(' ')); setRemoving(null); setEditing(null); setPublication(null); setLoading(true); setRefresh(x => x + 1); onDraftChanged()
    } catch (e) { setError(errorMessage(e)) } finally { setBusy(false) }
  }
  function editValue(draft: GeneratedDraft, lesson: Lesson): Edit { return { draftId: draft.id, workloadId: lesson.workloadId, number: lesson.number, version: draft.version, date: lesson.date, startsAt: lesson.startsAt.slice(0, 5), endsAt: lesson.endsAt.slice(0, 5), teacherId: lesson.teacherId, roomId: lesson.roomId } }
  const name = (kind: keyof Data, id: number) => data[kind].find(x => x.id === id)?.name ?? `Удалённая запись №${id}`
  const workloadById = new Map(workloads.map(row => [row.id, row.input]))
  const workloadIdentity = (id: number) => workloadById.get(id)
  const matchingWorkloads = workloads.filter(w => `${w.id} ${name('subjects', w.input.subjectId)} ${w.input.kind} ${w.input.participants.map(p => name('groups', p.groupId)).join(' ')} ${w.input.teacherIds.map(id => name('teachers', id)).join(' ')}`.toLocaleLowerCase('ru-RU').includes(workloadSearch.toLocaleLowerCase('ru-RU')))
  const workloadPages = Math.max(1, Math.ceil(matchingWorkloads.length / 25)), visibleWorkloadPage = Math.min(workloadPage, workloadPages)
  const selectedIds = new Set(selected)
  const selectedRows = workloads.filter(w => selectedIds.has(w.id))
  const remaining = selectedRows.reduce((sum, w) => sum + Math.max(0, w.input.lessonCount - w.assignedCount), 0)
  const startMode = calculationStartMode(selected.length, remaining)
  const mayStart = canEdit && !busy && !loading && calendars.some(calendar => calendar.id === calendarId)
    && selectedRows.length === selected.length && startMode !== 'blocked'
  const backgroundBudgetValid = isValidBackgroundBudget(backgroundSeconds)
  const startNote = !calendarId || !selected.length
    ? 'Выберите календарь и хотя бы одну запись нагрузки.'
    : startMode === 'blocked'
      ? 'Сократите выбор до 1000 записей и 10 000 новых пар.'
      : startMode === 'interactive'
        ? 'Небольшой объём: предварительный результат и ход расчёта появятся здесь.'
        : !backgroundBudgetValid
          ? 'Для фонового расчёта укажите целое число от 5 до 1800 секунд ниже.'
          : 'Большой объём: запустим фоновый расчёт. Страницу можно закрыть, результат останется в списке фоновых задач.'

  async function startBackground() {
    if (!mayStart || !backgroundBudgetValid || activeCalculation.current || backgroundStartPending.current) return
    backgroundStartPending.current = true
    setBusy(true); setError(''); setMessage('')
    try {
      const { id } = await api<{ id: string }>('/api/planning/calculation-jobs', {
        method: 'POST', body: JSON.stringify({ calculation: request, solverSeconds: backgroundSeconds }),
      }, session.token)
      setStartedJobId(id)
      setMessage('Фоновый расчёт поставлен в очередь. Ход задачи и готовый результат появятся в разделе «Фоновые расчёты».')
    } catch (e) { setError(errorMessage(e)) }
    finally { backgroundStartPending.current = false; setBusy(false) }
  }

  function startAutomatic() {
    if (!mayStart) return
    if (startMode === 'interactive') void calculate(request)
    else if (startMode === 'background') void startBackground()
  }

  const selectedAndMatching = [...new Set([...selected, ...matchingWorkloads.map(w => w.id)])]
  const selectedAndMatchingIds = new Set(selectedAndMatching)
  const matchingSelectionRemaining = workloads.filter(w => selectedAndMatchingIds.has(w.id)).reduce((sum, w) => sum + Math.max(0, w.input.lessonCount - w.assignedCount), 0)
  const matchingSelectionExceedsLimit = selectedAndMatching.length > backgroundLimits.workloads || matchingSelectionRemaining > backgroundLimits.remainingPairs
  const resultGroups = [...new Set((result?.placed ?? []).flatMap(lesson => lesson.participants.map(p => p.groupId)))]
    .sort((left, right) => name('groups', left).localeCompare(name('groups', right), 'ru') || left - right)
  const weekWorkloadIds = new Set(activeWeek?.workloadIds)
  const visibleResult = (result?.placed ?? []).filter(lesson =>
    (!resultGroup || lesson.participants.some(p => p.groupId === resultGroup)) &&
    (!activeWeek || (weekWorkloadIds.has(lesson.workloadId) && mondayOf(lesson.date).toISOString().slice(0, 10) === activeWeek.weekStart)))
    .sort((left, right) => left.date.localeCompare(right.date) || left.startsAt.localeCompare(right.startsAt) || left.workloadId - right.workloadId || left.number - right.number)
  const resultPages = Math.max(1, Math.ceil(visibleResult.length / 100)), visibleResultPage = Math.min(resultPage, resultPages)
  const pagedResult = visibleResult.slice((visibleResultPage - 1) * 100, visibleResultPage * 100)
  const resultDays = Object.entries(pagedResult.reduce<Record<string, Lesson[]>>((days, lesson) => {
    (days[lesson.date] ??= []).push(lesson)
    return days
  }, {})).sort(([left], [right]) => left.localeCompare(right)).map(([date, lessons]) => ({
    date,
    lessons: lessons.sort((left, right) => left.startsAt.localeCompare(right.startsAt) || left.workloadId - right.workloadId || left.number - right.number),
  }))
  const searchOutcomes: Record<string, string> = {
    optimal: 'Решатель завершил поиск лучшего варианта в построенной модели.',
    feasible: 'Решатель нашёл вариант, но не подтвердил его оптимальность.',
    no_candidates: 'Подходящих вариантов для модели не найдено.',
    no_solution: 'Решатель не нашёл допустимого варианта в построенной модели.',
    early_limit: 'Подготовка остановлена по пределу предварительных проверок.',
    candidate_limit: 'Подготовка остановлена по пределу вариантов.',
    comparison_limit: 'Подготовка остановлена по пределу проверок занятости.',
    gap_limit: 'Построение модели остановлено по пределу оценки окон.',
    solver_limit: 'Решатель остановлен до нахождения варианта.',
    model_invalid: 'Решатель не смог обработать модель.',
  }
  const phaseLabels: Record<string, string> = {
    connecting: 'Подключаемся к сервису планирования', catalog: 'Загружаем справочники', waiting: 'Ожидаем доступности данных планирования',
    occupancy: 'Проверяем существующую занятость', sequential: 'Расставляем занятия последовательно', sequential_placed: 'Пробная пара размещена', solver_prepare: 'Подготавливаем варианты для решателя',
    solver_solve: 'Решатель ищет совместимое расписание', saving: 'Сохраняем предварительный результат', complete: 'Предварительный расчёт завершён',
    cancelled: 'Расчёт отменён', failed: 'Расчёт не завершён',
  }
  const calculationStages = [
    { label: 'Данные', phases: ['connecting', 'catalog', 'waiting'] },
    { label: 'Занятость', phases: ['occupancy'] },
    { label: 'Последовательный поиск', phases: ['sequential', 'sequential_placed'] },
    { label: 'Дополнительный поиск', phases: ['solver_prepare', 'solver_solve'] },
    { label: 'Результат', phases: ['saving', 'complete'] },
  ]
  const dayLabel = (date: string) => new Date(`${date}T12:00:00`).toLocaleDateString('ru-RU', { weekday: 'long', day: 'numeric', month: 'long', year: 'numeric' })
  const matchesDraftSearch = (lesson: Lesson) => `${lesson.date} ${lesson.startsAt} ${lesson.endsAt} ${lesson.workloadId} ${lesson.kind} ${lesson.weekLabel ?? ''} ${name('subjects', lesson.subjectId)} ${name('teachers', lesson.teacherId)} ${name('rooms', lesson.roomId)} ${lesson.participants.map(p => name('groups', p.groupId)).join(' ')}`.toLocaleLowerCase('ru-RU').includes(draftSearch.toLocaleLowerCase('ru-RU'))
  return <details id="workload-calculation" className="card planning-option"><summary><span className="option-icon" aria-hidden="true">04</span><span className="option-copy"><strong>Расчёт по нагрузке</strong><small>Получите черновик, проверьте его и опубликуйте изменения.</small></span></summary>
    <p>Выберите сохранённый календарь и нагрузку. Поиск учитывает группы, подгруппы, преподавателей, аудитории, вместимость, оборудование, занятость и ограничения доступности. Полный результат можно сохранить в отдельный черновик, а затем отдельно просмотреть и подтвердить его публикацию.</p>
    <p>Составитель предпочитает аудиторию подходящего типа. Если нужен другой тип, пара может состояться при достаточной вместимости и наличии нужного оборудования; такой выбор будет отмечен в результате.</p>
    {error && <p role="alert" className="error">{error}</p>}<p role="status">{loading ? 'Загружаем данные для расчёта…' : busy ? 'Обрабатываем запрос…' : message}</p>
    <button disabled={busy || loading} onClick={() => { setLoading(true); setDisplayed(null); setCalendarId(0); setSelected([]); setRefresh(x => x + 1) }}>Обновить данные расчёта</button>
    <fieldset disabled={busy || loading || !canEdit}><label htmlFor="calculation-calendar">Календарь расчёта</label><select id="calculation-calendar" value={calendarId || ''} onChange={e => { setCalendarId(Number(e.target.value)); setDisplayed(null) }}><option value="">Выберите календарь</option>{calendars.map(c => <option key={c.id} value={c.id}>{c.input.name} · {c.input.from} – {c.input.to}</option>)}</select>
      <fieldset><legend>Нагрузка для расчёта</legend><p>Выбрано записей: {selected.length}; осталось разместить по загруженным данным: {remaining}. Выбор сохраняется при поиске и переходе между страницами.</p>
        <label htmlFor="calculation-workload-search">Поиск нагрузки для расчёта</label><input id="calculation-workload-search" value={workloadSearch} onChange={e => { setWorkloadSearch(e.target.value); setWorkloadPage(1) }} /><p>Найдено: {matchingWorkloads.length}; страница {visibleWorkloadPage} из {workloadPages}.</p>
        <p>В фоне можно выбрать до 1000 записей и 10 000 новых занятий. Выбор всего найденного действует на все страницы и сохраняет ранее выбранные записи.</p>
        <div className="actions"><button type="button" disabled={!matchingWorkloads.length || matchingSelectionExceedsLimit} onClick={() => { setSelected(selectedAndMatching); setDisplayed(null) }}>Выбрать всю найденную нагрузку</button><button type="button" disabled={!selected.length} onClick={() => { setSelected([]); setDisplayed(null) }}>Снять весь выбор нагрузки</button></div>
        {matchingSelectionExceedsLimit && <p role="note">Все выбранные и найденные записи вместе превышают предел фоновой задачи: {selectedAndMatching.length} записей, {matchingSelectionRemaining} новых занятий. Уточните поиск или снимите часть выбора.</p>}
        {matchingWorkloads.slice((visibleWorkloadPage - 1) * 25, visibleWorkloadPage * 25).map(w => <label className="check" key={w.id}><input type="checkbox" checked={selected.includes(w.id)} disabled={!selected.includes(w.id) && (selected.length >= backgroundLimits.workloads || remaining + Math.max(0, w.input.lessonCount - w.assignedCount) > backgroundLimits.remainingPairs)} onChange={() => { setSelected(selected.includes(w.id) ? selected.filter(id => id !== w.id) : [...selected, w.id]); setDisplayed(null) }} />№{w.id} · {name('subjects', w.input.subjectId)} · {w.input.kind} · {w.input.lessonCount} занятий · {w.input.participants.map(p => name('groups', p.groupId)).join(', ')}</label>)}{!workloads.length && <p>Добавьте нагрузку и обновите данные расчёта.</p>}
        {workloadPages > 1 && <div className="actions"><button type="button" disabled={visibleWorkloadPage <= 1} onClick={() => setWorkloadPage(visibleWorkloadPage - 1)}>Предыдущая нагрузка расчёта</button><button type="button" disabled={visibleWorkloadPage >= workloadPages} onClick={() => setWorkloadPage(visibleWorkloadPage + 1)}>Следующая нагрузка расчёта</button></div>}
        {selected.length > 0 && startMode === 'blocked' && <p role="alert">Предел фоновой задачи — 1000 записей и 10 000 новых занятий. Сократите выбор.</p>}
      </fieldset>
      <label className="check"><input type="checkbox" checked={spreadAcrossDays} onChange={e => { setSpreadAcrossDays(e.target.checked); setDisplayed(null) }} />Стараться распределить занятия одной нагрузки по разным дням</label><p>Учитываются также ранее сохранённые занятия той же нагрузки. Сначала алгоритм старается разместить как можно больше пар, затем — распределить их; желаемый результат не гарантируется.</p>
      <label className="check"><input type="checkbox" checked={spreadGroupDays} onChange={e => { setSpreadGroupDays(e.target.checked); setDisplayed(null) }} />Стараться распределить выбранные занятия группы по разным дням</label><p>Учитываются найденные занятия группы из черновиков, публикации и текущего расчёта. Подгруппы считаются одной группой; неоднозначно сопоставленные данные могут потребовать проверки. Если включены оба пожелания, алгоритм учитывает их вместе; одно может уступить другому.</p>
      <label className="check"><input type="checkbox" checked={minimizeGroupGaps} onChange={e => { setMinimizeGroupGaps(e.target.checked); setDisplayed(null) }} />Стараться уменьшить окна групп</label><p>Окно — свободный учебный интервал календаря между занятиями группы. Учитываются найденные существующие пары; короткие перерывы между интервалами окнами не считаются. Известные подгруппы оцениваются отдельно, общие пары учитываются для каждой. Неизвестные подгруппы не добавляются автоматически.</p>
      <label className="check"><input type="checkbox" checked={preferEarlier} onChange={e => { setPreferEarlier(e.target.checked); setDisplayed(null) }} />При прочих равных предпочитать более раннее начало занятий</label><p>Сначала алгоритм старается разместить больше занятий и выполнить остальные выбранные пожелания; при равенстве предпочитает меньшую сумму времени начала новых занятий. Существующие занятия не меняются.</p>
      <label className="check"><input type="checkbox" checked={balanceStudentDay} onChange={e => { setBalanceStudentDay(e.target.checked); setDisplayed(null) }} />Сбалансировать учебный день (эксперимент)</label>
      <p>После первого расчёта ищет переносы без конфликтов: меньше поздних пар, длинных дней, окон и выходов в субботу. Уже сохранённые занятия не меняет.</p>
      <label className="check"><input type="checkbox" checked={allowComputerRoomFallback} onChange={e => { setAllowComputerRoomFallback(e.target.checked); setDisplayed(null) }} />Если не влезает с ПК, предложить обычную аудиторию</label>
      <p>Сначала ищем подходящий компьютерный кабинет. Резервный вариант не отменяет пару, но требует подтверждения перед публикацией. Вместимость и остальные требования остаются обязательными.</p>
      <label className="check"><input type="checkbox" checked={allowUnverifiedCapacity} onChange={e => { setAllowUnverifiedCapacity(e.target.checked); setDisplayed(null) }} />Показать предварительные варианты с непроверенной вместимостью</label><p>Если численность группы или вместимость аудитории неизвестна, такие пары будут явно отмечены. При равном числе размещённых пар поиск предпочитает варианты с проверенной вместимостью. Непроверенные пары нельзя сохранить или опубликовать: сначала уточните справочники и повторите расчёт. Известное превышение вместимости по-прежнему исключается.</p>
      <p id="calculation-start-mode">{startNote} Черновик не будет создан, расписание не будет опубликовано.</p>
      <div className="actions">
        <button type="button" aria-describedby="calculation-start-mode"
          disabled={!mayStart || (startMode === 'background' && !backgroundBudgetValid)}
          style={mayStart && (startMode !== 'background' || backgroundBudgetValid) ? { color: '#fff', backgroundColor: '#424b9a', borderColor: '#424b9a' } : undefined}
          onClick={startAutomatic}>Составить расписание</button>
        <button type="button" disabled={!mayStart || startMode !== 'interactive'} onClick={() => void calculate(request)}>Рассчитать предварительно</button>
      </div>
    </fieldset>
    <BackgroundCalculationPanel name={name} partitioned={startMode === 'background'} resultDisabled={busy} token={session.token} canEdit={canEdit} disabled={!mayStart || !backgroundBudgetValid}
      seconds={backgroundSeconds} onSecondsChange={setBackgroundSeconds} onStart={() => void startBackground()}
      startedJobId={startedJobId} recentJobId={queuedAgain}
      onResult={(value, jobId, hasBaseline) => { setDisplayed({ result: value, source: { kind: 'background', jobId, hasBaseline } }); setQueuedAgain(null); setRerunError(''); setResultGroup(0); setResultPage(1); setSelectedResultWeek(null); setCalculationProgress({ phase: 'complete' }); setMessage('Открыт сохранённый итог фонового расчёта.'); setError('') }} />
    {calculationProgress && (calculationProgress.phase !== 'complete' || result) && <section className="calculation-progress" aria-label="Ход расчёта"><h3>Ход расчёта</h3><ol className="calculation-stages" aria-label="Этапы составления">{calculationStages.map((stage, index) => <li key={stage.label} className={`calculation-stage${stage.phases.includes(calculationProgress.phase) ? ' is-current' : ''}`} aria-current={stage.phases.includes(calculationProgress.phase) ? 'step' : undefined}><span>{index + 1}</span><strong>{stage.label}</strong></li>)}</ol><p role="status"><strong>{phaseLabels[calculationProgress.phase] ?? 'Выполняем расчёт'}</strong>{calculationProgress.current != null && calculationProgress.total != null && ` · нагрузка ${calculationProgress.current} из ${calculationProgress.total}`}{calculationProgress.pass != null && ` · проход ${calculationProgress.pass}`}{calculationProgress.placed != null && ` · размещено: ${calculationProgress.placed}`}</p><p>Показаны реальные этапы сервера. Время и окончательный результат заранее неизвестны.</p>{recentPlacements.length > 0 && <div className="calculation-trace"><h4>Последние пробные размещения</h4><p>Это события последовательного поиска. Следующий проход или решатель могут изменить пары; итог находится ниже.</p><ol>{recentPlacements.map(({ pass, lesson }, index) => <li key={`${pass}-${lesson.workloadId}-${lesson.number}-${index}`}>{lesson.capacityUnchecked && <p>Вместимость не проверена</p>}<div className="trace-time">{lesson.date} · {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} <span>· проход {pass}</span></div><div className="trace-links"><span><small>Дисциплина</small><strong>{name('subjects', lesson.subjectId)} · {lesson.kind}</strong></span><span><small>Группы</small><strong>{lesson.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')}</strong></span><span><small>Преподаватель</small><strong>{name('teachers', lesson.teacherId)}</strong></span><span><small>Аудитория</small><strong>{name('rooms', lesson.roomId)}</strong></span></div></li>)}</ol></div>}{busy && !['complete', 'failed', 'cancelled'].includes(calculationProgress.phase) && <button type="button" onClick={() => activeCalculation.current?.abort()}>Отменить расчёт</button>}</section>}
    {result && <div className="calculation-result"><div className="result-intro"><div><p className="section-kicker">ПРЕДВАРИТЕЛЬНЫЙ ПРОСМОТР</p><h3>Предварительный результат</h3><p>Проверьте предложенные занятия перед сохранением.</p></div><span className="calendar-badge">Расписание не опубликовано</span></div><p className="result-counts" role="status">Размещено: {result.placed.length}; не размещено: {result.unplaced.reduce((sum, item) => sum + item.count, 0)}.</p><p className="calculation-notice">{result.notice}</p>
      {canEdit && <div className="actions" id="calculation-rerun">
        <button type="button" disabled={busy} onClick={() => void rerun()}>Повторить с теми же параметрами</button>
        {queuedAgain && <p role="status">Новая задача поставлена в очередь. <a href="#background-calculation">Перейти к фоновым расчётам</a></p>}
      </div>}
      {busy && calculationProgress && !['complete', 'failed', 'cancelled'].includes(calculationProgress.phase) &&
        <p role="status">Пока идёт повторный расчёт, здесь показан предыдущий результат.</p>}
      {rerunError && <p role="alert">{rerunError}</p>}
      {displayed && (displayed.original || (displayed.source.kind === 'background' && displayed.source.hasBaseline)) &&
        <CalculationComparison key={result.calculationId} original={displayed.original}
          jobId={displayed.source.kind === 'background' ? displayed.source.jobId : undefined} current={result} token={session.token} name={name} />}
      {result.searchMethod === 'partitioned' && <section className="card" aria-label="Расчёт по частям"><h4>Расчёт по частям</h4>
        <p>Части рассчитаны с общей проверкой занятости преподавателей, аудиторий и групп.</p>
        {result.partitionReport ? <><p>Частей: {result.partitionReport.parts}; попыток совместного пересчёта: {result.partitionReport.repairAttempts}; улучшений при согласовании: {result.partitionReport.repairImprovements}.</p><p>Время попытки: {(result.partitionReport.elapsedMs / 1000).toFixed(1)} с.</p>{result.partitionReport.budgetExhausted && <p>Общий бюджет попытки исчерпан. Сохранён лучший найденный вариант; неполную задачу можно продолжить.</p>}</> : <p>Подробный отчёт о частях недоступен.</p>}
      </section>}
      {!!result.fallbackReport?.placed && <div className="card" role="note"><h4>Резервные аудитории без подтверждённых ПК</h4>
        <p>Благодаря резерву размещено пар: {result.fallbackReport.placed}. Они отмечены отдельно. Перед публикацией проверьте формат занятий.</p></div>}
      {result.qualityReport && <div className="card"><h4>Удобство учебного дня</h4>
        <p>Штраф: {result.qualityReport.before.penalty} → {result.qualityReport.after.penalty} (меньше лучше). Перенесено пар: {result.qualityReport.moves}, совместных переносов по две пары: {result.qualityReport.pairedMoves ?? 0}.</p>
        <p>Поздние пары: {result.qualityReport.before.late} → {result.qualityReport.after.late}. Выходы в субботу: {result.qualityReport.before.saturdays} → {result.qualityReport.after.saturdays}. Окна: {result.qualityReport.before.windows} → {result.qualityReport.after.windows}. Седьмые и следующие пары за день: {result.qualityReport.before.beyondSixth} → {result.qualityReport.after.beyondSixth}.</p>
        <p>Показатели считаются по группам и известным подгруппам. {result.qualityReport.limitReached ? 'Достигнут предел проверки переносов, показан лучший найденный вариант.' : 'Проверены одиночные и некоторые совместные переносы; глобальный оптимум не гарантируется.'}</p>
      </div>}
      {result.searchMethod !== 'partitioned' && result.searchReport && <><div className="card"><h4>Как получен результат</h4><p>Первый проход разместил {result.searchReport.initialPlaced} занятий. {result.searchMethod === 'checkpoint' ? 'Сохранён вариант предыдущей попытки; новый поиск его не улучшил.' : result.searchReport.attempted ? (result.searchMethod === 'cp-sat' ? `Дополнительный поиск улучшил результат: размещено ${result.searchReport.resultPlaced}.` : 'Дополнительный поиск не дал лучшего варианта в выполненной проверке; показан первый.') : 'Дополнительный поиск не запускался.'}</p>{result.searchReport.diagnostics && <div className="search-diagnostics"><p><strong>Подготовка дополнительного поиска:</strong> проверок преподавателей и групп — {result.searchReport.diagnostics.earlyChecks}; проверено сочетаний с аудиториями — {result.searchReport.diagnostics.candidatesChecked}; прошло известные проверки — {result.searchReport.diagnostics.candidatesAccepted}.</p><p>{searchOutcomes[result.searchReport.diagnostics.outcome] ?? 'Результат дополнительного поиска недоступен.'} Эти числа описывают поиск, а не подтверждение отсутствия ошибок в исходных данных.</p></div>}{result.spreadAcrossDays && <p>Новых дней для выбранных нагрузок: было {result.searchReport.initialNewDays}, стало {result.searchReport.resultNewDays}. Дни считаются отдельно для каждой нагрузки с учётом её сохранённых пар.</p>}{result.spreadGroupDays && <p>Новых дней занятий для выбранных групп: было {result.searchReport.initialGroupDays}, стало {result.searchReport.resultGroupDays}. Дни с уже известными занятиями не считаются новыми; для разных групп дни считаются отдельно.</p>}{result.minimizeGroupGaps && <p>Свободных учебных интервалов между занятиями выбранных групп и известных подгрупп: было {result.searchReport.initialGaps}, стало {result.searchReport.resultGaps}. Окна разных подгрупп считаются отдельно; неизвестные подгруппы не учитываются.</p>}{result.searchReport.limitReached && <p>Поиск достиг ограничения времени или размера; лучший вариант не гарантирован.</p>}</div>
      {result.preferEarlier && <p>Среднее время начала предложенных занятий: первый проход — {averageStart(result.searchReport.initialStartMinutes, result.searchReport.initialPlaced)}, результат — {averageStart(result.searchReport.resultStartMinutes, result.searchReport.resultPlaced)}. Округлено до минуты; если количество занятий различается, средние напрямую несопоставимы.</p>}</>}
      {result.alreadyScheduled.some(item => item.count > 0) && <><h4>Уже сохранено в черновиках</h4><ul>{result.alreadyScheduled.filter(item => item.count > 0).map(item => <li key={item.workloadId}>Нагрузка №{item.workloadId}: {item.count} из {item.target} занятий.</li>)}</ul></>}
      <details className="card" open={mapOpenedFor === result.calculationId}
        onToggle={event => {
          if (event.currentTarget.open) setMapOpenedFor(result.calculationId)
          else setMapOpenedFor(current => current === result.calculationId ? '' : current)
        }}>
        <summary>Карта недели по группам</summary>
        {mapOpenedFor === result.calculationId && <CalculationResultMap key={result.calculationId}
          result={result} workload={workloads} catalog={data}
          initialDate={displayed?.source.kind === 'preview' ? calendars.find(c => displayed.source.kind === 'preview' && c.id === displayed.source.request.calendarId)?.input.from : undefined} />}
      </details>
      {!!result.weekCoverage?.length && <CalculationWeekOverview key={result.calculationId} coverage={result.weekCoverage} name={name}
        restrictionEditor={canEdit ? { data, token: session.token, onChanged: onAvailabilityChanged } : undefined}
        onShow={selection => {
          setSelectedResultWeek({ ...selection, calculationId: result.calculationId })
          setResultGroup(0); setResultPage(1)
          lessonsHeading.current?.focus()
        }} />}
      {result.warnings.map(w => <p role="note" key={w}>{w}</p>)}
      {result.placed.some(item => item.capacityUnchecked) && <div className="unplaced-panel" role="note" aria-label="Пары с непроверенной вместимостью"><h4>Вместимость не проверена</h4><p>Для этих пар неизвестна численность группы или вместимость аудитории. Уточните данные в справочниках и рассчитайте заново; этот результат нельзя сохранить.</p>{result.placed.filter(item => item.capacityUnchecked).length > 100 && <p>Ниже показаны первые 100 таких пар. Все пары доступны постранично в предложенных занятиях.</p>}<ul>{result.placed.filter(item => item.capacityUnchecked).slice(0, 100).map(item => <li key={`${item.workloadId}-${item.number}`}>{item.date} {item.startsAt.slice(0, 5)} · {name('subjects', item.subjectId)} · {item.participants.map(p => name('groups', p.groupId)).join(', ')} · {name('rooms', item.roomId)}</li>)}</ul></div>}
      {!!result.unplaced.length && <div className="unplaced-panel" aria-label="Причины неразмещённых пар">
        <h4>Не размещены</h4><p>Ниже перечислены причины и что проверить. Неполный результат нового расчёта нельзя сохранить.</p>
        <UnplacedList rows={result.unplaced} identity={workloadIdentity} name={name} />
      </div>}
      {!!result.placed.length && <><h4 tabIndex={-1} ref={lessonsHeading}>Предложенные занятия</h4><p>Занятия сгруппированы по дням и расположены по времени. Общая пара показана одной карточкой со всеми участниками.</p><div className="result-filter">{activeWeek && <div className="actions">
        <p>Неделя с {activeWeek.weekStart}{activeWeek.workloadIds.length === 1 && ` · нагрузка №${activeWeek.workloadIds[0]}`}</p>
        <button type="button" onClick={() => { setSelectedResultWeek(null); setResultPage(1) }}>Показать все недели</button>
      </div>}<CatalogSearchPicker id="result-group" label="Показать занятия группы" required={false} value={resultGroup}
        options={resultGroups.map(id => ({ id, name: name('groups', id) }))} placeholder="Все группы · найди нужную"
        onChange={id => { setResultGroup(id); setResultPage(1) }} /><p role="status">Показано занятий: {visibleResult.length} из {result.placed.length}. Выбор меняет только просмотр; в черновик сохраняется весь результат.</p>{resultPages > 1 && <><p role="status">Страница результата: {visibleResultPage} из {resultPages}; на странице занятий: {pagedResult.length}.</p><div className="actions"><button type="button" disabled={visibleResultPage <= 1} onClick={() => setResultPage(visibleResultPage - 1)}>Предыдущие занятия результата</button><button type="button" disabled={visibleResultPage >= resultPages} onClick={() => setResultPage(visibleResultPage + 1)}>Следующие занятия результата</button></div></>}</div><div className="result-days">{resultDays.map(day => <section className="result-day" key={day.date} aria-label={`Занятия на ${day.date}`}><div className="result-day-heading"><h5>{dayLabel(day.date)}</h5><span>Занятий: {day.lessons.length}</span></div><ul className="result-lessons">{day.lessons.map(item => <li className="result-lesson" key={`${item.workloadId}-${item.number}`}><div className="result-time">{item.startsAt.slice(0, 5)}–{item.endsAt.slice(0, 5)}</div><div><strong>{name('subjects', item.subjectId)}</strong><p>{item.kind} · тип недели: {item.weekLabel ?? 'не указан'}</p>{item.capacityUnchecked && <p><strong>Вместимость не проверена</strong></p>}{item.computerRoomFallback && <p><strong>Резервная аудитория: ПК не подтверждены</strong></p>}{item.roomTypeMismatch && <p><strong>Тип аудитории отличается от предпочтительного</strong></p>}<p><span className="result-label">Группы:</span> {item.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')}</p><p><span className="result-label">Преподаватель:</span> {name('teachers', item.teacherId)} · <span className="result-label">Аудитория:</span> {name('rooms', item.roomId)}</p></div></li>)}</ul></section>)}</div></>}
      {canEdit && result.placed.length > 0 && !result.unplaced.length && !result.placed.some(item => item.capacityUnchecked) && <div className="result-save"><p>Занятия будут сохранены в отдельный черновик. Публикация выполняется позже и требует подтверждения.</p><button disabled={busy} onClick={() => void apply()}>Сохранить результат в черновик</button></div>}
    </div>}
    <h3>Черновики расчёта</h3>{!drafts.length && <p>Сохранённых черновиков пока нет.</p>}
    {!!drafts.length && <><label htmlFor="generated-search">Поиск занятий в черновиках</label><input id="generated-search" value={draftSearch} onChange={e => { setDraftSearch(e.target.value); setDraftPages({}); setRemovedPages({}) }} /><p>Поиск действует на активные и удалённые пары; выбор для публикации сохраняется.</p></>}
    {drafts.map(draft => {
      const active = draft.lessons.filter(matchesDraftSearch), removed = draft.removedLessons.filter(matchesDraftSearch)
      const pages = Math.max(1, Math.ceil(active.length / 25)), visible = Math.min(draftPages[draft.id] ?? 1, pages)
      const removedPageCount = Math.max(1, Math.ceil(removed.length / 25)), removedVisible = Math.min(removedPages[draft.id] ?? 1, removedPageCount)
      const selectedCount = selectedLessons.filter(x => x.draftId === draft.id).length
      return <details className="card" key={draft.id}><summary>Черновик от {new Date(draft.createdAt).toLocaleString('ru-RU', { timeZone: 'Europe/Moscow' })} · занятий: {draft.lessons.length}</summary>
      {canEdit && <button type="button" disabled={busy || loading || !draft.lessons.length} aria-expanded={dayEditor === draft.id} onClick={() => setDayEditor(dayEditor === draft.id ? null : draft.id)}>{dayEditor === draft.id ? 'Закрыть ручной режим' : 'Открыть день группы'}</button>}
      {canEdit && dayEditor === draft.id && <DraftDayEditor draft={draft} calendar={calendars.find(c => c.id === draft.calendarId)} data={data} session={session}
        unavailable={busy || loading} onSaved={({ lesson, version }) => {
          setDrafts(previous => previous.map(current => current.id !== draft.id || current.version >= version ? current : {
            ...current, version, lessons: current.lessons.map(row => row.workloadId === lesson.workloadId && row.number === lesson.number ? lesson : row),
          }))
          setEditing(null); setRemoving(null); setPublication(null); onDraftChanged()
        }} />}
      {canEdit && draft.lessons.length > 0 && <PartialRecalculation key={draft.version + ":" + refresh} draft={draft} token={session.token}
        name={name} identity={workloadIdentity} unavailable={busy || loading} onBusyChange={setBusy} onApplied={saved => {
          setDrafts(previous => previous.map(current => current.id !== saved.id || current.version >= saved.version ? current : saved))
          setEditing(value => value?.draftId === draft.id ? null : value)
          setRemoving(value => value?.draftId === draft.id ? null : value)
          setPublication(value => value?.draftId === draft.id ? null : value)
          setSelectedLessons(values => values.filter(value => value.draftId !== draft.id))
          setDayEditor(value => value === draft.id ? null : value)
          setMessage('Выбранные занятия пересчитаны в черновике. Остальные пары и публикация не изменились.')
          onDraftChanged()
        }} />}
      <p>Активные занятия занимают ресурсы в планировании. Удаление пары из черновика не снимает её с публикации; удаление нужно подтвердить отдельно.</p>
      <p>Найдено активных: {active.length}; страница {visible} из {pages}. Выбрано для публикации: {selectedCount}, включая скрытые поиском.</p>
      {canEdit && selectedCount > 0 && <button disabled={busy} onClick={() => { setSelectedLessons(selectedLessons.filter(x => x.draftId !== draft.id)); setPublication(null) }}>Снять выбор в черновике</button>}
      <ul>{active.slice((visible - 1) * 25, visible * 25).map(lesson => <li key={`${lesson.workloadId}-${lesson.number}`}>
        {lesson.computerRoomFallback && <strong>Резервная аудитория: ПК не подтверждены. </strong>}
        {lesson.roomTypeMismatch && <strong>Тип аудитории отличается от предпочтительного. </strong>}
        {canEdit && <label className="check"><input type="checkbox" checked={selectedLessons.some(x => x.draftId === draft.id && x.workloadId === lesson.workloadId && x.number === lesson.number)} onChange={e => { const item = { draftId: draft.id, workloadId: lesson.workloadId, number: lesson.number }; setSelectedLessons(e.target.checked ? [...selectedLessons, item] : selectedLessons.filter(x => !(x.draftId === item.draftId && x.workloadId === item.workloadId && x.number === item.number))); setPublication(null) }} />Выбрать для публикации нагрузку №{lesson.workloadId}, занятие {lesson.number}</label>}
        {lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {name('subjects', lesson.subjectId)} · {lesson.kind} · тип недели: {lesson.weekLabel ?? 'не указан'} · {lesson.participants.map(p => `${name('groups', p.groupId)}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {name('teachers', lesson.teacherId)} · {name('rooms', lesson.roomId)} {canEdit && <><button disabled={busy} onClick={() => { setPublication(null); setEditing(editValue(draft, lesson)) }}>Изменить занятие нагрузки №{lesson.workloadId}, номер {lesson.number}</button><button disabled={busy} onClick={() => setRemoving(editValue(draft, lesson))}>Удалить занятие нагрузки №{lesson.workloadId}, номер {lesson.number}</button></>}</li>)}</ul>
      {pages > 1 && <div className="actions"><button disabled={busy || visible <= 1} onClick={() => setDraftPages({ ...draftPages, [draft.id]: visible - 1 })}>Предыдущие пары черновика</button><button disabled={busy || visible >= pages} onClick={() => setDraftPages({ ...draftPages, [draft.id]: visible + 1 })}>Следующие пары черновика</button></div>}
      {!!draft.removedLessons.length && <details><summary>Удалённые занятия: {draft.removedLessons.length}</summary><p>Публичное расписание меняется только после отдельного подтверждения публикации удаления. Найдено: {removed.length}; страница {removedVisible} из {removedPageCount}.</p><ul>{removed.slice((removedVisible - 1) * 25, removedVisible * 25).map(lesson => <li key={`${lesson.workloadId}-${lesson.number}`}>
        {canEdit && <label className="check"><input type="checkbox" checked={selectedLessons.some(x => x.draftId === draft.id && x.workloadId === lesson.workloadId && x.number === lesson.number)} onChange={e => { const item = { draftId: draft.id, workloadId: lesson.workloadId, number: lesson.number }; setSelectedLessons(e.target.checked ? [...selectedLessons, item] : selectedLessons.filter(x => !(x.draftId === item.draftId && x.workloadId === item.workloadId && x.number === item.number))); setPublication(null) }} />Выбрать удаление нагрузки №{lesson.workloadId}, занятие {lesson.number}</label>}
        {lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {name('subjects', lesson.subjectId)} · {name('teachers', lesson.teacherId)} · {name('rooms', lesson.roomId)} {canEdit && <button disabled={busy} onClick={() => void changeRemoval(editValue(draft, lesson), true)}>Восстановить занятие нагрузки №{lesson.workloadId}, номер {lesson.number}</button>}</li>)}</ul>
        {removedPageCount > 1 && <div className="actions"><button disabled={busy || removedVisible <= 1} onClick={() => setRemovedPages({ ...removedPages, [draft.id]: removedVisible - 1 })}>Предыдущие удалённые пары</button><button disabled={busy || removedVisible >= removedPageCount} onClick={() => setRemovedPages({ ...removedPages, [draft.id]: removedVisible + 1 })}>Следующие удалённые пары</button></div>}</details>}
      {canEdit && <div className="actions"><button disabled={busy} onClick={() => void previewPublication(draft.id)}>Посмотреть публикацию черновика расчёта</button><button disabled={busy || !selectedLessons.some(x => x.draftId === draft.id)} onClick={() => void previewPublication(draft.id, true)}>Посмотреть публикацию выбранных пар</button><button disabled={busy} onClick={() => setDeleting(draft.id)}>Удалить черновик расчёта</button></div>}
    </details>})}
    {removing && <div className="card"><p>Удалить занятие нагрузки №{removing.workloadId}, номер {removing.number} из черновика? Публичное расписание не изменится.</p><button disabled={busy} onClick={() => void changeRemoval(removing, false)}>Подтвердить удаление рассчитанной пары</button> <button disabled={busy} onClick={() => setRemoving(null)}>Отмена</button></div>}
    {editing && <form className="card" onSubmit={saveLesson}><h3>Изменение занятия нагрузки №{editing.workloadId}, номер {editing.number}</h3><p>Состав участников и вид занятия сохраняются. Дата, длительность и преподаватель должны соответствовать исходным календарю и нагрузке.</p><fieldset disabled={busy}>
      <label htmlFor="generated-date">Дата рассчитанного занятия</label><input id="generated-date" type="date" required value={editing.date} onChange={e => setEditing({ ...editing, date: e.target.value })} />
      <label htmlFor="generated-start">Начало рассчитанного занятия</label><input id="generated-start" type="time" required value={editing.startsAt} onChange={e => setEditing({ ...editing, startsAt: e.target.value })} />
      <label htmlFor="generated-end">Конец рассчитанного занятия</label><input id="generated-end" type="time" required value={editing.endsAt} onChange={e => setEditing({ ...editing, endsAt: e.target.value })} />
      <CatalogSearchPicker id="generated-teacher" label="Преподаватель рассчитанного занятия" placeholder="Введи фамилию преподавателя"
        options={data.teachers.filter(t => workloads.find(w => w.id === editing.workloadId)?.input.teacherIds.includes(t.id))}
        value={editing.teacherId} onChange={teacherId => setEditing({ ...editing, teacherId })} />
      <CatalogSearchPicker id="generated-room" label="Аудитория рассчитанного занятия" placeholder="Введи номер или название аудитории"
        options={data.rooms} value={editing.roomId} onChange={roomId => setEditing({ ...editing, roomId })} />
      <button type="submit" disabled={!editing.teacherId || !editing.roomId}>Сохранить рассчитанное занятие</button> <button type="button" onClick={() => setEditing(null)}>Отменить изменение рассчитанного занятия</button>
    </fieldset></form>}
    {publication && <div className="card"><h3>Просмотр публикации рассчитанного черновика</h3><p>{publication.selection ? `Выбрано пар: ${publication.selection.length}.` : 'Публикуется весь черновик.'} Будет добавлено: {publication.added}; обновлено: {publication.updated}; удалено: {publication.removed}. Остальные опубликованные занятия сохраняются. Исходная публичная версия: {publication.baseRevision}.</p>
      {!!publication.preservedLiveEdits && <p role="note">Сохранены прямые изменения. Количество пар — {publication.preservedLiveEdits}. Редактировать и восстанавливать их можно в рабочем расписании.</p>}
      {bulkComputerReserve && <section aria-label="Подтверждение резервных аудиторий"><fieldset className="draft-day__warning" disabled={busy}>
        <legend>Резервные аудитории без подтверждённых ПК</legend>
        <p>Резервных пар: {reserveCount}. Они останутся в расписании с отметкой для студентов. Занятость, доступность и остальные требования проверяются повторно.</p>
        <label className="check"><input type="checkbox" checked={approvedComputerReserve} onChange={event => setApprovedComputerReserve(event.currentTarget.checked)} />Подтверждаю резервные аудитории для всех {reserveCount} пар</label>
      </fieldset>
        <div className="actions"><button disabled={busy || !allExceptionsApproved} onClick={() => void publish()}>Опубликовать с резервными аудиториями</button><button disabled={busy} onClick={() => setPublication(null)}>Отменить просмотр публикации</button></div>
      </section>}
      <ul>{publication.lessons.slice((publicationPage - 1) * 25, publicationPage * 25).map(lesson => <li key={lesson.id}>{lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {lesson.subject} · тип недели: {lesson.weekType ?? 'не указан'} · {lesson.participants.map(p => `${p.group}${p.subgroup ? `, подгруппа ${p.subgroup}` : ''}`).join('; ')} · {lesson.teacher} · {lesson.room}{lesson.replacementStatus === 'computer-room-fallback' && <strong> · ПК не подтверждены</strong>}</li>)}</ul>
      {publicationPageCount > 1 && <div className="actions"><span>Страница публикации {publicationPage} из {publicationPageCount}</span><button disabled={busy || publicationPage <= 1} onClick={() => setPublicationPage(publicationPage - 1)}>Предыдущие пары публикации</button><button disabled={busy || publicationPage >= publicationPageCount} onClick={() => setPublicationPage(publicationPage + 1)}>Следующие пары публикации</button></div>}
      {!!publication.removedLessons.length && <><h4>Будут удалены из публикации</h4><ul>{publication.removedLessons.map(lesson => <li key={lesson.id}>{lesson.date} {lesson.startsAt.slice(0, 5)}–{lesson.endsAt.slice(0, 5)} · {lesson.subject} · {lesson.teacher} · {lesson.room}</li>)}</ul></>}
      {!bulkComputerReserve && !!publicationExceptions.length && <fieldset className="draft-day__warning" disabled={busy}>
        <legend>Пары с исключениями</legend>
        <p>Отметьте каждую пару, которую хотите показать студентам несмотря на указанное исключение. Резервный кабинет не разрешает накладки и не отменяет проверку остальных требований. Чтобы исключить пару из публикации, вернитесь к черновику и выберите нужные занятия.</p>
        {publicationExceptions.length > 200 && <p>Выберите для отдельной публикации не больше 200 пар.</p>}
        {publicationExceptions.length <= 200 && publicationExceptions.map(row => {
          const key = exceptionKey(row)
          return <div key={key}>
            <label className="check"><input type="checkbox" checked={approvedExceptions.includes(key)} onChange={event => {
              const enabled = event.currentTarget.checked
              setApprovedExceptions(previous => enabled ? [...previous, key] : previous.filter(item => item !== key))
            }} />Опубликовать как исключение: {row.subject} · {row.date} {row.startsAt.slice(0, 5)}–{row.endsAt.slice(0, 5)}</label>
            <ul>{row.reasons.map(reason => <li key={reason}>{reason}</li>)}</ul>
          </div>
        })}
      </fieldset>}
      {!bulkComputerReserve && <><button disabled={busy || !allExceptionsApproved} onClick={() => void publish()}>{publicationExceptions.length ? 'Опубликовать с исключениями' : 'Подтвердить публикацию рассчитанного черновика'}</button> <button disabled={busy} onClick={() => setPublication(null)}>Отменить просмотр публикации</button></>}
    </div>}
    {deleting && <div className="card"><p>Удалить выбранный черновик расчёта и освободить его ресурсы? Публичное расписание не изменится.</p><button disabled={busy} onClick={() => void removeDraft()}>Подтвердить удаление черновика расчёта</button> <button disabled={busy} onClick={() => setDeleting(null)}>Отмена</button></div>}
  </details>
}
