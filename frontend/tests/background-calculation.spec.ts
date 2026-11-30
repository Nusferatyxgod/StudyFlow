import { expect, test } from '@playwright/test'

test('Фоновый результат доступен после закрытия страницы и повторного входа', async ({ page, request }) => {
  test.skip(process.env.RUN_BACKGROUND_JOB_TEST !== '1', 'Отдельный стенд фоновых задач')
  test.setTimeout(60_000)
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = `Фон UI ${Date.now()}`
  async function entry(kind: string, fields: object) {
    const response = await request.post(`/api/catalog/${kind}`, { headers, data: { name: tag + kind, ...fields } })
    expect(response.status()).toBe(201)
    return (await response.json()).id as number
  }
  async function planning(kind: string, input: object) {
    const response = await request.post(`/api/planning/${kind}`, { headers, data: { version: 0, input } })
    expect(response.ok()).toBeTruthy()
    return (await response.json()).id as number
  }
  const subject = await entry('subjects', { code: tag })
  const group = await entry('groups', { studentCount: 20 })
  const teacher = await entry('teachers', { subjectIds: [subject] })
  const equipment = await entry('equipment', {})
  await entry('rooms', { capacity: 25, equipmentIds: [equipment], equipmentKnown: true, roomType: 'Лекционная' })
  const calendar = await planning('calendars', { name: tag, from: '2038-09-06', to: '2038-09-12', slots: [{ weekday: 1, startsAt: '09:00', endsAt: '10:30' }], excludedDates: [], weeks: [] })
  const workload = await planning('workload', { subjectId: subject, participants: [{ groupId: group, subgroup: 0 }], teacherIds: [teacher], kind: 'Практика', from: '2038-09-06', to: '2038-09-12', lessonCount: 1, durationMinutes: 90, equipmentIds: [equipment], weekLabels: [], weekTargets: [{ weekStart: '2038-09-06', lessonCount: 1 }] })
  async function open() {
    await page.goto('/')
    await page.getByRole('button', { name: 'Справочники и вход' }).click()
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByRole('button', { name: 'Планирование', exact: true }).click()
    await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  }
  await open()
  await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
  await page.getByLabel('Предел работы решателя, секунд').fill('5')
  const created = page.waitForResponse(r => r.url().endsWith('/api/planning/calculation-jobs') && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Запустить в фоне' }).click()
  const { id } = await (await created).json()
  await open()
  const panel = page.getByRole('region', { name: 'Фоновые расчёты' })
  const row = panel.locator(`[data-job-id="${id}"]`)
  await expect(row.getByText('Завершён', { exact: true })).toBeVisible({ timeout: 15_000 })
  await row.getByRole('button', { name: 'Посмотреть сохранённый вариант' }).click()
  await expect(panel.getByText('Сохранённый вариант · занятий: 1')).toBeVisible()
  await row.getByRole('button', { name: 'Открыть итог ниже' }).click()
  await expect(page.getByRole('button', { name: 'Сохранить результат в черновик' })).toBeVisible()
  const overview = page.getByRole('region', { name: 'Нагрузка по неделям' })
  await expect(overview.getByText('План 2 ч. · в черновиках 0 ч. · в расчёте 2 ч. · осталось 0 ч.')).toBeVisible()
  await overview.getByRole('button', { name: 'Показать пары недели' }).click()
  await expect(page.getByRole('region', { name: 'Занятия на 2038-09-06' })).toBeVisible()
  await panel.scrollIntoViewIfNeeded()
  await panel.screenshot({ path: '../output/playwright/background-calculation.png' })

  const restriction = await planning('unavailability', { kind: 'teachers', resourceId: teacher, date: '2038-09-06',
    startsAt: '09:00', endsAt: '10:30', reason: 'Учебное совещание' })
  await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
  const blockedJob = page.waitForResponse(r => r.url().endsWith('/api/planning/calculation-jobs') && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Запустить в фоне' }).click()
  const { id: blockedId } = await (await blockedJob).json()
  const blockedRow = panel.locator(`[data-job-id="${blockedId}"]`)
  await blockedRow.getByRole('button', { name: 'Открыть итог ниже' }).click({ timeout: 15_000 })
  await overview.getByText(`Диагностика нагрузки №${workload}`, { exact: true }).click()
  await expect(overview.getByText(/Недоступен преподаватель · 1/)).toBeVisible()
  await expect(overview.locator('.week-diagnosis').getByText(/Учебное совещание/)).toBeVisible()
  await expect(overview.getByText('Свободные варианты для одной пары')).toHaveCount(0)
  await overview.screenshot({ path: '../output/playwright/calculation-week-diagnosis.png' })

  const restrictionPath = `/api/planning/unavailability/${restriction}`
  const original = await (await request.get(restrictionPath, { headers })).json()
  const concurrent = await request.put(restrictionPath, { headers, data: {
    version: original.version, input: { ...original.input, reason: 'Уточнённое совещание' }
  } })
  expect(concurrent.ok()).toBeTruthy()
  await overview.getByRole('button', { name: `Открыть ограничение №${restriction}` }).click()
  const editor = overview.getByRole('region', { name: `Изменить ограничение №${restriction}` })
  await expect(editor).toBeFocused()
  await expect(editor.getByRole('note')).toContainText('После расчёта ограничение изменилось')
  await expect(editor.getByLabel('Причина недоступности')).toHaveValue('Уточнённое совещание')
  await expect(editor.getByRole('button', { name: 'Сохранить ограничение', exact: true })).toBeDisabled()
  await editor.getByRole('button', { name: 'Редактировать актуальную версию' }).click()
  await editor.getByLabel('Начало недоступности').fill('11:00')
  await editor.getByLabel('Конец недоступности').fill('12:30')
  await editor.screenshot({ path: '../output/playwright/calculation-restriction-editor.png' })
  await editor.getByRole('button', { name: 'Сохранить ограничение', exact: true }).click()
  await expect(overview.getByText('Ограничение изменено. Запустите новый расчёт с актуальными данными.')).toBeVisible()
  const adjusted = await request.post('/api/planning/workload-calculation/preview', { headers,
    data: { calendarId: calendar, workloadIds: [workload] } })
  expect(adjusted.ok()).toBeTruthy()
  expect((await adjusted.json()).placed).toHaveLength(1)
})
