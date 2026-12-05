import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'

test('Составитель показывает выигрыш от баланса учебного дня', async ({ page, request }) => {
  test.skip(process.env.RUN_SCHEDULE_QUALITY_TEST !== '1', 'Отдельный тестовый стенд')
  const password = process.env.DISPATCHER_PASSWORD!
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = `Баланс дня ${Date.now()}`
  async function create(path: string, data: object) {
    const response = await request.post(`/api/${path}`, { headers, data })
    expect(response.ok()).toBeTruthy()
    return (await response.json()).id as number
  }
  const subjectId = await create('catalog/subjects', { name: tag })
  const groupId = await create('catalog/groups', { name: tag, studentCount: 30 })
  const teacherId = await create('catalog/teachers', { name: tag, subjectIds: [subjectId] })
  const equipmentId = await create('catalog/equipment', { name: tag })
  await create('catalog/rooms', { name: tag, capacity: 30, equipmentKnown: true, equipmentIds: [equipmentId] })
  const from = '2097-06-03', to = '2097-06-08'
  const times = [['08:30', '10:05'], ['10:15', '11:50'], ['12:00', '13:35'], ['14:15', '15:50'], ['16:00', '17:35'], ['17:45', '19:20']]
  const calendar = await create('planning/calendars', { version: 0, input: { name: tag, from, to, excludedDates: [],
    slots: [1, 2].flatMap(weekday => times.map(([startsAt, endsAt]) => ({ weekday, startsAt, endsAt }))) } })
  const workload = await create('planning/workload', { version: 0, input: { kind: 'Лабораторная', subjectId, from, to,
    teacherIds: [teacherId], equipmentIds: [equipmentId], participants: [{ groupId, subgroup: 0 }], durationMinutes: 95, lessonCount: 6 } })

  await page.goto('/planner')
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
  await page.getByRole('checkbox', { name: /Сбалансировать учебный день/ }).check()
  await page.getByRole('button', { name: 'Рассчитать предварительно', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Удобство учебного дня' })).toBeVisible()
  await expect(page.locator('.result-lesson')).toHaveCount(6)
  await expect(page.getByText(/Поздние пары: 1 → 0/)).toBeVisible()
  await expect(page.getByText(/Штраф: \d+ → 0/)).toBeVisible()
})

test('Пара без ПК остаётся в расписании только после подтверждения диспетчера', async ({ page, request }) => {
  test.setTimeout(180_000)
  test.skip(process.env.RUN_SCHEDULE_QUALITY_TEST !== '1', 'Отдельный тестовый стенд')
  const password = process.env.DISPATCHER_PASSWORD!
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = `Резерв кабинета ${Date.now()}`
  async function create(path: string, data: object) {
    const response = await request.post(`/api/${path}`, { headers, data })
    expect(response.ok()).toBeTruthy()
    return (await response.json()).id as number
  }
  const subjectId = await create('catalog/subjects', { name: tag })
  const groupId = await create('catalog/groups', { name: tag, studentCount: 30 })
  const teacherId = await create('catalog/teachers', { name: tag, subjectIds: [subjectId] })
  const requirement = await create('catalog/equipment', { name: tag })
  const snapshot = await (await request.get('/api/catalog/snapshot', { headers })).json()
  const pc = snapshot.equipment.find((item: { name: string }) => item.name === 'Компьютеры')?.id ??
    await create('catalog/equipment', { name: 'Компьютеры' })
  await create('catalog/rooms', { name: tag, capacity: 30, equipmentKnown: true, equipmentIds: [requirement] })
  const from = '2097-06-03'
  const calendar = await create('planning/calendars', { version: 0, input: { name: tag, from, to: from, excludedDates: [],
    slots: [{ weekday: 1, startsAt: '08:30', endsAt: '10:05' }] } })
  const workload = await create('planning/workload', { version: 0, input: { kind: 'Лабораторная', subjectId, from, to: from,
    teacherIds: [teacherId], equipmentIds: [requirement, pc], participants: [{ groupId, subgroup: 0 }], durationMinutes: 95, lessonCount: 1 } })
  await page.goto('/planner')
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
  await expect(page.getByRole('checkbox', { name: /Если не влезает с ПК/ })).toBeChecked()
  await page.getByRole('button', { name: 'Рассчитать предварительно', exact: true }).click()
  await expect(page.locator('.result-lesson')).toContainText('Резервная аудитория: ПК не подтверждены')
  await page.getByRole('button', { name: 'Сохранить результат в черновик' }).click()
  await page.getByText(/Черновик от .*занятий: 1$/).locator('..').filter({ hasText: tag }).locator(':scope > summary').click()
  const preview = page.waitForResponse(r => r.url().endsWith('/publication-preview') && r.request().method() === 'POST', { timeout: 90_000 })
  await page.getByRole('button', { name: 'Посмотреть публикацию черновика расчёта' }).click()
  const previewResult = await preview
  expect(previewResult.ok(), await previewResult.text()).toBeTruthy()
  const card = page.getByRole('heading', { name: 'Просмотр публикации рассчитанного черновика' }).locator('..')
  const publish = card.getByRole('button', { name: 'Опубликовать с исключениями' })
  await expect(publish).toBeDisabled()
  await card.getByRole('checkbox', { name: /Опубликовать как исключение/ }).check()
  const sent = page.waitForResponse(r => r.url().endsWith('/confirm-exceptions') && r.request().method() === 'POST', { timeout: 90_000 })
  await publish.click()
  expect((await sent).ok()).toBeTruthy()

  await page.goto('/schedule')
  await page.getByLabel('Поиск в расписании', { exact: true }).fill(tag)
  await expect(page.getByText('Пара состоится · ПК не подтверждены', { exact: true })).toBeVisible()
})

test('Диспетчер подтверждает все 201 резервную пару одним действием', async ({ page, request }, info) => {
  test.skip(process.env.RUN_SCHEDULE_QUALITY_TEST !== '1', 'Отдельный тестовый стенд')
  test.setTimeout(180_000)
  const password = process.env.DISPATCHER_PASSWORD!
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = 'Тест массовой публикации ' + randomUUID().slice(0, 8)
  async function create(path: string, data: object) {
    const response = await request.post(`/api/${path}`, { headers, data })
    expect(response.ok()).toBeTruthy()
    return (await response.json()).id as number
  }
  const subjectId = await create('catalog/subjects', { name: tag })
  const requirement = await create('catalog/equipment', { name: tag })
  const snapshot = await (await request.get('/api/catalog/snapshot', { headers })).json()
  const pc = snapshot.equipment.find((item: { name: string }) => item.name === 'Компьютеры')?.id ??
    await create('catalog/equipment', { name: 'Компьютеры' })
  const from = '2097-07-01', to = '2097-08-25'
  const times = [['08:30', '10:05'], ['10:15', '11:50'], ['12:00', '13:35']]
  const calendarId = await create('planning/calendars', { version: 0, input: { name: tag, from, to, excludedDates: [],
    slots: [1, 2, 3, 4, 5].flatMap(weekday => times.map(([startsAt, endsAt]) => ({ weekday, startsAt, endsAt }))) } })
  const workloadIds: number[] = []
  for (let i=1; i<=3; i++) {
    await create('catalog/rooms', { name: `${tag} ауд. ${i}`, capacity: 30, equipmentKnown: true, equipmentIds: [requirement] })
    const groupId = await create('catalog/groups', { name: `${tag} группа ${i}`, studentCount: 30 })
    const teacherId = await create('catalog/teachers', { name: `${tag} преподаватель ${i}`, subjectIds: [subjectId] })
    workloadIds.push(await create('planning/workload', { version: 0, input: { kind: 'Лабораторная', subjectId, from, to,
      teacherIds: [teacherId], equipmentIds: [requirement, pc], participants: [{ groupId, subgroup: 0 }], durationMinutes: 95, lessonCount: 67 } }))
  }
  const origin = '/api/planning/calculation-jobs'
  const job = await request.post(origin, { headers, data: { calculation: { calendarId, workloadIds, allowComputerRoomFallback: true }, solverSeconds: 30 } })
  expect(job.status()).toBe(202)
  const { id } = await job.json()
  await expect.poll(async () => (await (await request.get(`${origin}/${id}`, { headers })).json()).status, { timeout: 45_000 }).toBe('completed')
  const result = await (await request.get(`${origin}/${id}/result`, { headers })).json()
  expect(result.placed).toHaveLength(201)
  expect(result.fallbackReport.placed).toBe(201)
  const applied = await request.post(`/api/planning/workload-calculation/${result.calculationId}/apply`, { headers })
  expect(applied.ok()).toBeTruthy()

  await page.goto('/planner')
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  await page.getByText(/Черновик от .*занятий: 201$/).locator('..').filter({ hasText: tag }).locator(':scope > summary').click()
  const before = (await (await request.get('/api/public/version')).json()).revision
  const preview = page.waitForResponse(r => r.url().endsWith('/publication-preview') && r.request().method() === 'POST', { timeout: 90_000 })
  await page.getByRole('button', { name: 'Посмотреть публикацию черновика расчёта' }).click()
  const previewResult = await preview
  expect(previewResult.ok(), await previewResult.text()).toBeTruthy()
  const card = page.getByRole('heading', { name: 'Просмотр публикации рассчитанного черновика' }).locator('..')
  const publish = card.getByRole('button', { name: 'Опубликовать с резервными аудиториями' })
  await expect(publish).toBeDisabled()
  await expect(card.getByText('Страница публикации 1 из 9')).toBeVisible()
  await card.getByRole('button', { name: 'Следующие пары публикации' }).click()
  await expect(card.getByText('Страница публикации 2 из 9')).toBeVisible()
  await expect(card.getByRole('listitem')).toHaveCount(25)
  await card.getByRole('checkbox', { name: 'Подтверждаю резервные аудитории для всех 201 пар' }).check()
  await expect(publish).toBeEnabled()
  await card.getByRole('region', { name: 'Подтверждение резервных аудиторий' }).screenshot({path: info.outputPath('bulk-reserve.png'), animations: 'disabled'})
  const response = page.waitForResponse(r => r.url().endsWith('/confirm-computer-reserve') && r.request().method() === 'POST', { timeout: 90_000 })
  await publish.click()
  const sent = await response
  expect(sent.ok()).toBeTruthy()
  expect(sent.request().postDataJSON()).toEqual({ expectedCount: 201 })
  await expect(page.getByText(/Опубликовано исключений: 201/)).toBeVisible()
  const visible = await (await request.get(`/api/public/search?kind=groups&q=${encodeURIComponent(tag)}`)).json()
  expect(visible.total).toBe(201)
  expect(visible.lessons.every((lesson: { replacementStatus: string }) => lesson.replacementStatus === 'computer-room-fallback')).toBeTruthy()
  expect((await (await request.get('/api/public/version')).json()).revision).toBeGreaterThan(before)
})
