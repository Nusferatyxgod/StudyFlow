import { expect, test } from '@playwright/test'

test('Восстановление пары: конфликт не меняет черновик', async ({ page, request }) => {
  test.skip(process.env.RUN_BATCH_OCCUPANCY_TEST !== '1', 'Нужен отдельный API-сценарий общей занятости')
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
  const subject = data.subjects.find((s: { name: string }) => s.name === 'Пакетная проверка')
  const teacher = data.teachers.find((s: { name: string }) => s.name === 'Пакетный преподаватель 0')
  const room = data.rooms.find((s: { name: string }) => s.name === 'Пакетная аудитория 2')
  const group = data.groups.find((s: { name: string }) => s.name === 'Пакетная группа 4')
  const created = await request.post('/api/planning/lessons', { headers, data: { groupId: group.id, teacherId: teacher.id, roomId: room.id, subjectId: subject.id, date: '2026-12-26', startsAt: '15:00', endsAt: '16:30' } })
  expect(created.ok()).toBeTruthy()
  const manual = await created.json()
  try {
    const drafts = await (await request.get('/api/planning/imports', { headers })).json()
    let target: { id: string } | undefined
    let rowId = 0
    let version = 0
    for (const draft of drafts.filter((d: { name: string }) => d.name === 'Пакетный черновик 0')) {
      const rows = await (await request.get(`/api/planning/imports/${draft.id}/lessons?removed=true`, { headers })).json()
      const row = rows.lessons.find((l: { date: string }) => l.date === '2026-12-26')
      if (row) { target = draft; rowId = row.id; version = rows.version; break }
    }
    expect(target).toBeTruthy()
    // Используем уже выданную Identity сессию: повторный вход может попасть под ограничение частоты.
    await page.route('**/api/auth/login', route => route.fulfill({ status: 200, json: session }), { times: 1 })
    await page.goto('/')
    await page.getByRole('link', { name: 'Войти', exact: true }).click()
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByRole('link', { name: 'Составитель', exact: true }).click()
    await page.getByText('Импорт и экспорт', { exact: true }).click()
    await page.getByLabel('Сохранённые импорты').selectOption(target!.id)
    await page.getByLabel('Показать удалённые занятия', { exact: true }).check()
    await page.getByRole('button', { name: `Восстановить импортированное занятие №${rowId}`, exact: true }).click()
    await expect(page.getByRole('alert')).toContainText('ручной черновик')
    await expect(page.getByRole('button', { name: `Восстановить импортированное занятие №${rowId}`, exact: true })).toBeVisible()
    expect((await (await request.get(`/api/planning/imports/${target!.id}/lessons`, { headers })).json()).version).toBe(version)
    await page.screenshot({ path: '../output/playwright/batch-occupancy-restore-conflict.png', fullPage: true })
  } finally {
    expect((await request.delete(`/api/planning/lessons/${manual.id}`, { headers })).status()).toBe(204)
  }
})
