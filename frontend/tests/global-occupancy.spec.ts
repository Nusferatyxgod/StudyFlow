import { expect, test } from '@playwright/test'

test('Общий конфликт: источник ошибки и сохранение введённой аудитории', async ({ page, request }) => {
  test.skip(process.env.RUN_GLOBAL_OCCUPANCY_TEST !== '1', 'Нужен отдельный API-сценарий общей занятости')
  test.setTimeout(90000)
  let response = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  const deadline = Date.now() + 65000
  while (response.status() === 429 && Date.now() < deadline) {
    await new Promise(resolve => setTimeout(resolve, 2000))
    response = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  }
  expect(response.ok()).toBeTruthy()
  const session = await response.json()
  const headers = { Authorization: `Bearer ${session.token}` }
  const data = await (await request.get('/api/catalog/snapshot', { headers })).json()
  const subject = data.subjects.find((s: { name: string }) => s.name === 'Глобальная проверка')
  const teacher = data.teachers.find((s: { name: string }) => s.name === 'Глобальный преподаватель 0')
  const room = data.rooms.find((s: { name: string }) => s.name === 'Глобальная аудитория 2')
  const group = data.groups.find((s: { name: string }) => s.name === 'Глобальная группа 4')
  const created = await request.post('/api/planning/lessons', { headers, data: { groupId: group.id, teacherId: teacher.id, roomId: room.id, subjectId: subject.id, date: '2026-12-20', startsAt: '09:00', endsAt: '10:30' } })
  expect(created.ok()).toBeTruthy()
  const manual = await created.json()
  try {
    const drafts = await (await request.get('/api/planning/imports', { headers })).json()
    let target: { id: string } | undefined
    let rowId = 0
    let version = 0
    for (const draft of drafts.filter((d: { name: string }) => d.name.startsWith('Глобальный черновик'))) {
      const rows = await (await request.get(`/api/planning/imports/${draft.id}/lessons`, { headers })).json()
      const row = rows.lessons.find((l: { date: string }) => l.date === '2026-12-20')
      if (row) { target = draft; rowId = row.id; version = rows.version; break }
    }
    expect(target).toBeTruthy()
    // Повторно используем выданную тесту сессию, чтобы второй вход не упирался в лимит Identity.
    await page.route('**/api/auth/login', route => route.fulfill({ status: 200, json: session }), { times: 1 })
    await page.goto('/')
    await page.getByRole('link', { name: 'Войти', exact: true }).click()
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByRole('link', { name: 'Составитель', exact: true }).click()
    await page.getByText('Импорт и экспорт', { exact: true }).click()
    await page.getByLabel('Сохранённые импорты').selectOption(target!.id)
    await page.getByRole('button', { name: `Изменить импортированное занятие №${rowId}`, exact: true }).click()
    await page.getByLabel('Найти аудиторию для импортированной пары').fill(room.name)
    await page.getByRole('button', { name: `Назначить аудиторию ${room.name}`, exact: true }).click()
    await page.getByRole('button', { name: 'Сохранить импортированное занятие', exact: true }).click()
    await expect(page.getByRole('alert')).toContainText('ручной черновик')
    await expect(page.getByText(`Аудитория: ${room.name}`, { exact: true })).toBeVisible()
    expect((await (await request.get(`/api/planning/imports/${target!.id}/lessons`, { headers })).json()).version).toBe(version)
    await page.screenshot({ path: '../output/playwright/global-occupancy-conflict.png', fullPage: true })
  } finally {
    expect((await request.delete(`/api/planning/lessons/${manual.id}`, { headers })).status()).toBe(204)
  }
})
