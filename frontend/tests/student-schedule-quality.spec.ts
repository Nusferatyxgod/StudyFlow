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
  const from = '2026-09-07', to = '2026-09-12'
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
