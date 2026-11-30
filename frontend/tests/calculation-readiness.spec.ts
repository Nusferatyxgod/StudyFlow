import { expect, test } from '@playwright/test'

test('Отчёт за семестр группирует общие причины и сохраняет детали каждой недели', async ({ page, request }) => {
  test.setTimeout(60_000)
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  expect(login.ok()).toBeTruthy()
  const { token } = await login.json()
  const headers = { Authorization: `Bearer ${token}` }
  const tag = `Проверка семестра ${Date.now()}`
  const firstGroupName = 'ОП-31 (тест)'
  const secondGroupName = 'ОП-32 (тест)'
  const created: string[] = []
  async function createCatalog(kind: string, name: string, fields: object = {}) {
    const response = await request.post(`/api/catalog/${kind}`, { headers, data: { name, ...fields } })
    expect(response.status()).toBe(201)
    const { id } = await response.json() as { id: number }
    created.push(`/api/catalog/${kind}/${id}`)
    return id
  }
  async function createPlanning(kind: string, input: object) {
    const response = await request.post(`/api/planning/${kind}`, { headers, data: { version: 0, input } })
    expect(response.ok()).toBeTruthy()
    const { id, version } = await response.json() as { id: number; version: number }
    created.push(`/api/planning/${kind}/${id}?version=${version}`)
    return id
  }
  try {
    const firstGroup = await createCatalog('groups', firstGroupName)
    const secondGroup = await createCatalog('groups', secondGroupName)
    const subject = await createCatalog('subjects', tag)
    const teacher = await createCatalog('teachers', `${tag} преподаватель`, { subjectIds: [subject] })
    const from = '2037-09-07'
    const to = '2037-11-29'
    const calendar = await createPlanning('calendars', { name: tag, from, to, slots: [{ weekday: 1, startsAt: '09:00', endsAt: '10:30' }], excludedDates: [], weeks: [] })
    const workloads: number[] = []
    for (let index = 0; index < 27; index++) {
      const weekTargets = [{ weekStart: from, lessonCount: index === 0 ? 2 : 1 }]
      const participants = [{ groupId: firstGroup, subgroup: 0 }]
      if (index % 2 === 0) {
        participants.push({ groupId: secondGroup, subgroup: 0 })
        weekTargets.push({ weekStart: '2037-09-14', lessonCount: 1 })
      }
      const lessonCount = weekTargets.reduce((total, week) => total + week.lessonCount, 0)
      workloads.push(await createPlanning('workload', { subjectId: subject, participants, teacherIds: [teacher], kind: 'Практика',
        from, to, lessonCount, durationMinutes: 91, equipmentIds: [], weekTargets }))
    }

    await page.goto('/')
    await page.getByRole('button', { name: 'Справочники и вход' }).click()
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByRole('button', { name: 'Планирование', exact: true }).click()
    await page.getByText('Расчёт по нагрузке', { exact: true }).click()
    await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
    await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
    await page.getByRole('button', { name: 'Выбрать всю найденную нагрузку' }).click()
    const readiness = page.getByRole('region', { name: 'Готовность к расчёту' })
    const check = readiness.getByRole('button', { name: 'Проверить исходные данные' })
    await check.click()
    await expect(readiness.getByRole('status')).toContainText('Проверено записей — 27')
    const firstCause = readiness.getByRole('listitem').filter({ has: page.getByRole('heading', { name: `Численность группы · ${firstGroupName}` }) })
    const secondCause = readiness.getByRole('listitem').filter({ has: page.getByRole('heading', { name: `Численность группы · ${secondGroupName}` }) })
    await expect(firstCause).toContainText('Затронуто записей нагрузки — 27')
    await expect(secondCause).toContainText('Затронуто записей нагрузки — 14')
    await expect(firstCause.getByRole('button', { name: 'Уточнить численность групп' })).toHaveCount(1)
    const calendarIssues = readiness.getByRole('region', { name: 'Интервалы календаря' })
    await expect(calendarIssues).toContainText('Затронуто недель — 2')
    await readiness.screenshot({ path: '../output/playwright/calculation-readiness-causes.png' })
    await calendarIssues.getByRole('button', { name: 'Проблемные недели' }).click()
    const week = calendarIssues.getByRole('listitem').filter({ has: page.getByRole('heading', { name: /Интервалы недели с 7 сентября 2037/ }) })
    await expect(week).toContainText('Затронуто записей нагрузки — 27')
    const nextWeek = calendarIssues.getByRole('listitem').filter({ has: page.getByRole('heading', { name: /Интервалы недели с 14 сентября 2037/ }) })
    await expect(nextWeek).toContainText('Затронуто записей нагрузки — 14')
    await week.getByRole('button', { name: 'Затронутые нагрузки' }).click()
    await expect(week.getByText('осталось пар — 2', { exact: false })).toBeVisible()
    await week.getByRole('button', { name: 'Следующие нагрузки' }).click()
    const last = week.getByRole('button', { name: `№${workloads.at(-1)} · ${tag}` })
    await last.click()
    await expect(page.getByRole('heading', { name: `Изменение нагрузки №${workloads.at(-1)}` })).toBeFocused()
    await page.getByRole('button', { name: 'Вернуться к проверке данных' }).click()
    await firstCause.getByRole('button', { name: 'Уточнить численность групп' }).click()
    await expect(page.getByLabel('Название', { exact: true })).toHaveValue(firstGroupName)
    await page.getByLabel('Численность группы (пусто — неизвестна)').fill('20')
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click()
    await page.getByRole('button', { name: 'Вернуться к проверке данных' }).click()
    await check.click()
    await expect(readiness.getByRole('status')).toContainText('Проверено записей — 27')
    await expect(firstCause).toHaveCount(0)
    await expect(secondCause).toContainText('Затронуто записей нагрузки — 14')
  } finally {
    for (const url of created.reverse()) {
      const response = await request.delete(url, { headers })
      expect(response.ok(), url).toBeTruthy()
    }
  }
})
