import { createHash, randomUUID } from 'node:crypto'
import { writeFile } from 'node:fs/promises'
import { expect, test, type APIResponse } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.skip(process.env.RUN_LIVE_RESTORE_TEST !== '1', 'Requires an isolated full-archive stack.')
test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

function fingerprint(value: unknown): string {
  const canonical = JSON.stringify(value, (_key, item) => {
    if (item === null || typeof item !== 'object' || Array.isArray(item)) return item
    return Object.fromEntries(Object.entries(item).sort(([a], [b]) => a.localeCompare(b)))
  })
  return createHash('sha256').update(canonical).digest('hex')
}

test('прямой перенос сохраняется при дополнении из черновика, отмена восстанавливается через интерфейс', async ({ page, request, baseURL }, testInfo) => {
  test.setTimeout(600_000)
  const base = new URL(baseURL!)
  expect(['127.0.0.1', 'localhost']).toContain(base.hostname)
  expect(base.port).not.toBe('18080')
  expect(process.env.STUDYFLOW_PUBLISHED_URL).toBeTruthy()
  expect(process.env.PUBLICATION_KEY).toBeTruthy()
  async function json(response: APIResponse, status = 200) {
    expect(response.status(), (await response.text()).slice(0, 500)).toBe(status)
    return response.json()
  }
  const session = await json(await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } }))
  const headers = { Authorization: 'Bearer ' + session.token }
  async function snapshot() {
    return json(await request.get(process.env.STUDYFLOW_PUBLISHED_URL + '/api/internal/snapshot', {
      headers: { 'X-Publish-Key': process.env.PUBLICATION_KEY! }, timeout: 300_000,
    }))
  }
  const initial = await snapshot()
  expect(initial.lessons.length).toBeGreaterThanOrEqual(338_628)
  const baseline = new Map<number, string>(initial.lessons.map((row: { id: number }) => [row.id, fingerprint(row)]))
  delete initial.lessons
  const tag = 'Codex-' + randomUUID().slice(0, 8)
  async function entry(kind: string, suffix: string, fields = {}) {
    return json(await request.post('/api/catalog/' + kind, { headers, data: { name: tag + '-' + suffix, ...fields } }), 201)
  }
  const group = await entry('groups', 'group', { studentCount: 20 })
  const subject = await entry('subjects', 'subject')
  const blockerSubject = await entry('subjects', 'blocking')
  const equipment = await entry('equipment', 'equipment')
  const teacher = await entry('teachers', 'teacher', { subjectIds: [subject.id, blockerSubject.id] })
  const room = await entry('rooms', 'room', { capacity: 30, equipmentIds: [equipment.id], equipmentKnown: true })
  const calendar = await json(await request.post('/api/planning/calendars', { headers, data: { version: 0, input: {
    name: tag, from: '2097-06-03', to: '2097-06-04', excludedDates: [], slots: [
      { weekday: 1, startsAt: '09:00', endsAt: '10:30' }, { weekday: 2, startsAt: '09:00', endsAt: '10:30' },
    ],
  } } }))
  const work = await json(await request.post('/api/planning/workload', { headers, data: { version: 0, input: {
    kind: 'Лекция', subjectId: subject.id, participants: [{ groupId: group.id, subgroup: 0 }], teacherIds: [teacher.id],
    from: '2097-06-03', to: '2097-06-04', lessonCount: 2, durationMinutes: 90, equipmentIds: [equipment.id],
  } } }))
  const calculation = await json(await request.post('/api/planning/workload-calculation/preview', { headers,
    data: { calendarId: calendar.id, workloadIds: [work.id] } }))
  expect(calculation.placed).toHaveLength(2)
  expect(calculation.unplaced).toHaveLength(0)
  const draft = await json(await request.post(`/api/planning/workload-calculation/${calculation.calculationId}/apply`, { headers }))
  const sourcePath = `/api/planning/generated-drafts/${draft.id}`
  const firstPlan = await json(await request.post(sourcePath + '/publication-preview-selected', { headers,
    data: { lessons: [{ workloadId: work.id, number: 1 }] } }))
  await json(await request.post(sourcePath + `/publication-plans/${firstPlan.id}/confirm`, { headers, timeout: 300_000 }))
  const groupPath = '/api/public/schedule?group=' + encodeURIComponent(group.name)
  const first = (await json(await request.get(groupPath)))[0]

  await page.goto('/planner')
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByText('Перенести опубликованную пару', { exact: true }).click()
  await chooseCatalogOption(page, 'Группа опубликованной пары', group.name)
  async function find(date: string) {
    await page.getByLabel('Текущая дата пары', { exact: true }).fill(date)
    const loaded = page.waitForResponse(response => response.url().includes('/api/planning/published-lessons?'))
    await page.getByRole('button', { name: 'Найти пары', exact: true }).click()
    expect((await loaded).status()).toBe(200)
  }
  async function submit(name: string, path: string, status = 200) {
    const finished = page.waitForResponse(response => response.url().includes(path) && response.request().method() !== 'GET', { timeout: 300_000 })
    await page.getByRole('button', { name, exact: true }).click()
    expect((await finished).status()).toBe(status)
  }
  await find(first.date)
  await page.getByRole('button', { name: 'Перенести пару', exact: true }).click()
  await page.getByLabel('Новая дата', { exact: true }).fill('2097-06-05')
  await submit('Посмотреть изменение', '/move-preview')
  await submit('Опубликовать перенос одной пары', '/move')
  const moved = (await json(await request.get(groupPath)))[0]
  expect(moved.date).toBe('2097-06-05')
  expect(moved.id).toBe(first.id)

  await page.locator('#workload-calculation > summary').click()
  const draftCard = page.locator('#workload-calculation details.card').filter({ hasText: `Выбрать для публикации нагрузку №${work.id}, занятие 1` })
  await draftCard.locator('summary').first().click()
  await submit('Посмотреть публикацию черновика расчёта', '/publication-preview')
  await expect(page.getByRole('note').filter({ hasText: 'Сохранены прямые изменения. Количество пар — 1.' })).toBeVisible()
  await submit('Подтвердить публикацию рассчитанного черновика', '/publication-plans/')
  const together = await json(await request.get(groupPath))
  expect(together).toHaveLength(2)
  expect(together.find((row: { id: number }) => row.id === first.id)).toEqual(moved)

  await find(moved.date)
  await page.getByRole('button', { name: 'Отменить пару', exact: true }).click()
  await submit('Посмотреть: отмена пары', '/published-changes/preview')
  await submit('Подтвердить: отмена пары', '/published-changes/confirm')
  expect((await json(await request.get(groupPath))).some((row: { id: number }) => row.id === first.id)).toBe(false)
  const afterCancel = await json(await request.get('/api/public/version'))
  const restoreChange = { revision: afterCancel.revision, operation: 'restore', lessonId: first.id }
  const studentSession = await json(await request.post('/api/auth/login', { data: { login: 'student', password: process.env.STUDENT_PASSWORD } }))
  const studentHeaders = { Authorization: 'Bearer ' + studentSession.token }
  const selectionPath = '/api/planning/published-lessons?group=' + encodeURIComponent(group.name) + '&date=' + moved.date
  expect((await request.get(selectionPath)).status()).toBe(401)
  expect((await request.get(selectionPath, { headers: studentHeaders })).status()).toBe(403)
  for (const action of ['preview', 'confirm']) {
    expect((await request.post('/api/planning/published-changes/' + action, { data: restoreChange })).status()).toBe(401)
    expect((await request.post('/api/planning/published-changes/' + action, { headers: studentHeaders, data: restoreChange })).status()).toBe(403)
  }
  const unavailable = await json(await request.post('/api/planning/unavailability', { headers, data: { version: 0, input: {
    kind: 'teachers', resourceId: teacher.id, date: moved.date, startsAt: moved.startsAt, endsAt: moved.endsAt, reason: tag,
  } } }))
  for (const action of ['preview', 'confirm']) {
    expect((await request.post('/api/planning/published-changes/' + action, { headers, data: restoreChange })).status()).toBe(409)
  }
  expect((await request.delete(`/api/planning/unavailability/${unavailable.id}?version=1`, { headers })).status()).toBe(204)
  const sourcePreview = await json(await request.post(sourcePath + '/publication-preview', { headers }))
  expect(sourcePreview.preservedLiveEdits).toBe(1)
  expect(sourcePreview.added).toBe(0)

  const addition = { groupId: group.id, subjectId: blockerSubject.id, teacherId: teacher.id, roomId: room.id,
    date: moved.date, startsAt: moved.startsAt, endsAt: moved.endsAt, equipmentIds: [equipment.id] }
  async function change(data: Record<string, unknown>) {
    const version = await json(await request.get('/api/public/version'))
    return json(await request.post('/api/planning/published-changes/confirm', { headers, data: { revision: version.revision, ...data }, timeout: 300_000 }))
  }
  await change({ operation: 'add', lesson: addition })
  const blocker = (await json(await request.get(groupPath))).find((row: { subject: string }) => row.subject === blockerSubject.name)
  await find(moved.date)
  const cancelledRegion = page.getByRole('region', { name: 'Отменённые рабочие пары' })
  const cancelledCard = cancelledRegion.getByRole('listitem').filter({ hasText: subject.name })
  await cancelledCard.getByRole('button', { name: 'Восстановить пару', exact: true }).click()
  await submit('Посмотреть: восстановление пары', '/published-changes/preview', 409)
  await expect(page.getByRole('alert')).toContainText('Пересечение')
  await expect(page.getByRole('button', { name: 'Подтвердить: восстановление пары' })).toHaveCount(0)
  const blocked = await request.post('/api/planning/published-changes/confirm', { headers,
    data: { revision: (await json(await request.get('/api/public/version'))).revision, operation: 'restore', lessonId: first.id } })
  // The direct endpoint must enforce the same conflict check as the preview.
  expect(blocked.status()).toBe(409)
  await change({ operation: 'remove', lessonId: blocker.id })
  await find(moved.date)
  await cancelledCard.getByRole('button', { name: 'Восстановить пару', exact: true }).click()
  const beforePreview = await json(await request.get('/api/public/version'))
  const history = await json(await request.get('/api/planning/publications', { headers }))
  await submit('Посмотреть: восстановление пары', '/published-changes/preview')
  expect(await json(await request.get('/api/public/version'))).toEqual(beforePreview)
  expect(await json(await request.get('/api/planning/publications', { headers }))).toEqual(history)
  await page.screenshot({ path: testInfo.outputPath('restore-preview.png') })
  await change({ operation: 'add', lesson: { ...addition, date: '2097-06-06' } })
  const extra = (await json(await request.get(groupPath))).find((row: { date: string }) => row.date === '2097-06-06')
  expect(extra.id).toBeGreaterThan(blocker.id)
  await submit('Подтвердить: восстановление пары', '/published-changes/confirm', 409)
  await expect(page.getByRole('alert')).toContainText('Расписание изменилось')
  await find(moved.date)
  await cancelledCard.getByRole('button', { name: 'Восстановить пару', exact: true }).click()
  await submit('Посмотреть: восстановление пары', '/published-changes/preview')
  await submit('Подтвердить: восстановление пары', '/published-changes/confirm')
  const restored = (await json(await request.get(groupPath))).find((row: { id: number }) => row.id === first.id)
  expect(restored).toEqual(moved)
  await find(moved.date)
  await expect(page.getByRole('button', { name: 'Перенести пару', exact: true })).toHaveCount(1)
  await page.screenshot({ path: testInfo.outputPath('restored-pair.png') })

  const final = await snapshot()
  const damaged: number[] = []
  let preserved = 0
  for (const row of final.lessons) {
    const expected = baseline.get(row.id)
    if (expected === undefined) continue
    preserved++
    if (fingerprint(row) !== expected) damaged.push(row.id)
  }
  expect(preserved).toBe(baseline.size)
  expect(damaged).toEqual([])
  expect(final.notice).toEqual(initial.notice)
  expect(final.cancelledLessons.some((row: { id: number }) => row.id === first.id)).toBe(false)
  expect(final.protectedOrigins).toContain(moved.originKey)
  const student = await page.context().newPage()
  await student.goto('/schedule')
  await student.getByRole('searchbox', { name: 'Группа', exact: true }).fill(group.name)
  await student.getByRole('button', { name: 'Выбрать ' + group.name, exact: true }).click()
  await expect(student.getByRole('heading', { name: subject.name, exact: true })).toHaveCount(2)
  await student.close()
  const evidence = { baseline: baseline.size, preserved, damaged, restoredId: restored.id,
    cancelledRevision: afterCancel.revision, finalRevision: final.revision, group: group.name,
    checks: ['source publication preserves direct move and adds another pair', 'restore preview is read-only',
      'restore conflict and unavailability denied in preview and confirm', 'anonymous/student restore denied',
      'stale restore denied', 'restored pair retains all fields and ID',
      'cancelled ID is reserved', 'student UI displays restored pair', 'all baseline JSON records preserved'] }
  await writeFile(testInfo.outputPath('acceptance.json'), JSON.stringify(evidence, null, 2))
  console.log(JSON.stringify(evidence))
})
