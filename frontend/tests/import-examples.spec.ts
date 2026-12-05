import { expect, test } from '@playwright/test'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

test('примеры всех форм импорта скачиваются; отчёты читаются и готовят нагрузку', async ({ page }) => {
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
    } })
    if (path === '/api/public/version') return route.fulfill({ json: { revision: 1 } })
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  const section = page.locator('#schedule-import')
  await section.getByText('Импорт и экспорт', { exact: true }).click()
  await section.getByText('Загрузить расписание из JSON', { exact: true }).click()
  async function example(container: typeof section, name: string) {
    const link = container.getByRole('link', { name, exact: true })
    await expect(link).toBeVisible()
    await expect(link).toHaveAttribute('download', '')
    const target = await link.getAttribute('href')
    const response = await page.request.get(target!)
    expect(response.ok()).toBe(true)
    return response.body()
  }
  const schedule = await example(section, 'Скачать пример папки JSON (ZIP)')
  expect(schedule.subarray(0, 2).toString()).toBe('PK')
  await section.getByText('Загрузить расписание из Excel', { exact: true }).click()
  expect((await example(section, 'Скачать шаблон Excel')).subarray(0, 2).toString()).toBe('PK')

  await section.getByText('Импорт справочников JSON', { exact: true }).click()
  for (const [label, entity] of [['группы', 'groups'], ['преподаватели', 'teachers'], ['дисциплины', 'subjects'], ['аудитории', 'rooms'], ['оборудование', 'equipment']]) {
    const content = JSON.parse((await example(section, label)).toString())
    expect(content).toMatchObject({ schemaVersion: '0.1', entityType: entity })
    expect(content.items).toHaveLength(1)
  }
  await page.getByText('Учебная нагрузка', { exact: true }).click()
  const workload = page.locator('.planning-option').filter({ has: page.getByText('Учебная нагрузка', { exact: true }) })
  await workload.getByText('Загрузить нагрузку из Excel или JSON', { exact: true }).click()
  expect((await example(workload, 'Скачать шаблон Excel')).subarray(0, 2).toString()).toBe('PK')
  expect((await example(workload, 'Скачать пример JSON')).length).toBeGreaterThan(0)

  await workload.getByText('Подготовить нагрузку из учебного плана ДГТУ', { exact: true }).click()
  const studyPlan = await example(workload, 'Скачать пример отчёта учебного плана (JSON)')
  await workload.getByLabel('Файл отчёта учебного плана').setInputFiles({
    name: 'study-plan-example.json', mimeType: 'application/json', buffer: studyPlan,
  })
  await expect(workload.getByRole('button', { name: 'Подготовить: практика, 12 пар', exact: true })).toBeVisible()

  await workload.getByText('Подготовить приблизительную нагрузку по расписанию', { exact: true }).click()
  const estimate = await example(workload, 'Скачать пример оценки по расписанию (JSON)')
  await workload.getByLabel('Файл оценки по расписанию').setInputFiles({
    name: 'observed-hours-example.json', mimeType: 'application/json', buffer: estimate,
  })
  await expect(workload.getByRole('button', { name: 'Подготовить оценку · наблюдений: 1', exact: true })).toBeVisible()
})
