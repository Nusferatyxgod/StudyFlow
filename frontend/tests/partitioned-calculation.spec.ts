import { expect, test } from '@playwright/test'

test('Расчёт 201 пары по частям и постраничный просмотр', async ({ page, request }) => {
  test.skip(process.env.RUN_BACKGROUND_JOB_TEST !== '1', 'Отдельный стенд фоновых задач')
  test.setTimeout(60_000)
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = `Части UI ${Date.now()}`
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
  const calendar = await planning('calendars', { name: tag, from: '2041-01-01', to: '2041-07-20', slots: Array.from({ length: 7 }, (_, i) => ({ weekday: i + 1, startsAt: '09:00', endsAt: '10:30' })), excludedDates: [], weeks: [] })
  const workload = await planning('workload', { subjectId: subject, participants: [{ groupId: group, subgroup: 0 }], teacherIds: [teacher], kind: 'Практика', from: '2041-01-01', to: '2041-07-20', lessonCount: 201, durationMinutes: 90, equipmentIds: [equipment], weekLabels: [] })
  async function openCalculation({ signIn }: { signIn: boolean }) {
    await page.goto('/')
    await page.getByRole('link', { name: 'Справочники и вход' }).click()
    if (signIn) {
      await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
      await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
      await page.getByRole('button', { name: 'Войти', exact: true }).click()
    }
    await expect(page.getByRole('button', { name: 'Выйти', exact: true })).toBeVisible()
    await page.getByRole('button', { name: 'Планирование', exact: true }).click()
    await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  }
  await openCalculation({ signIn: true })
  await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
  await page.getByLabel('Общий бюджет попытки, секунд').fill('60')
  await expect(page.getByRole('button', { name: 'Рассчитать предварительно', exact: true })).toBeDisabled()
  const created = page.waitForResponse(r => r.url().endsWith('/api/planning/calculation-jobs') && r.request().method() === 'POST')
  await expect(page.getByText(/Большой объём: запустим фоновый расчёт/)).toBeVisible()
  await page.getByRole('button', { name: 'Составить расписание', exact: true }).click()
  const { id } = await (await created).json()
  await openCalculation({ signIn: false })
  const panel = page.getByRole('region', { name: 'Фоновые расчёты' })
  const row = panel.locator(`[data-job-id="${id}"]`)
  await expect(row.getByText('Завершён', { exact: true })).toBeVisible({ timeout: 15_000 })
  await row.getByRole('button', { name: 'Посмотреть сохранённый вариант' }).click()
  await expect(panel.getByText('Сохранённый вариант · занятий: 201')).toBeVisible()
  await row.getByRole('button', { name: 'Открыть итог ниже' }).click()
  await expect(page.getByRole('button', { name: 'Сохранить результат в черновик' })).toBeVisible()
  await expect(page.locator('.result-lesson')).toHaveCount(100)
  await page.getByRole('button', { name: 'Следующие занятия результата' }).click()
  await expect(page.locator('.result-lesson')).toHaveCount(100)
  await page.getByRole('button', { name: 'Следующие занятия результата' }).click()
  await expect(page.locator('.result-lesson')).toHaveCount(1)
  await panel.getByRole('button', { name: 'Следующие занятия сохранённого варианта' }).click()
  await expect(panel.getByText('Страница сохранённого варианта: 2 из 5; на странице занятий: 50.')).toBeVisible()
  await panel.scrollIntoViewIfNeeded()
  await panel.screenshot({ path: '../output/playwright/partitioned-calculation.png' })
  const replayResponse = page.waitForResponse(r => new URL(r.url()).pathname.endsWith(`/${id}/rerun`) && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Повторить с теми же параметрами' }).click()
  const replay = await replayResponse
  expect(replay.status()).toBe(202)
  const { id: replayId } = await replay.json()
  const replayRow = panel.locator(`[data-job-id="${replayId}"]`)
  await expect(replayRow.getByText(/размещено 201 из 201/)).toBeVisible({ timeout: 15_000 })
  await replayRow.getByRole('button', { name: 'Открыть итог ниже' }).click()
  await expect(page.locator('.result-lesson')).toHaveCount(100)
})
