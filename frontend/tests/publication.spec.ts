import { expect, test } from '@playwright/test'

test('Ресурсы импортированной пары: поиск, сохранение и отдельная публикация', async ({ page, request }) => {
  test.skip(process.env.RUN_PUBLICATION_TEST !== '1', 'Нужен подготовленный API-сценарий ресурсов')
  test.setTimeout(90000)
  let login = await page.request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  const deadline = Date.now() + 65000
  while (login.status() === 429 && Date.now() < deadline) {
    await new Promise(resolve => setTimeout(resolve, 2000))
    login = await page.request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  }
  expect(login.ok()).toBeTruthy()
  const headers = { Authorization: `Bearer ${(await login.json()).token}` }
  const subjects = await (await request.get('/api/catalog/subjects', { headers })).json()
  const subject = subjects.find((s: { name: string }) => s.name === 'Ресурсы — дисциплина')
  const teacherName = `Ресурсы — третий ${Date.now()}`
  const roomName = `Ресурсы — запасная ${Date.now()}`
  const teacher = await request.post('/api/catalog/teachers', { headers, data: { name: teacherName, subjectIds: [subject.id] } })
  expect(teacher.status()).toBe(201)
  const room = await request.post('/api/catalog/rooms', { headers, data: { name: roomName, capacity: 50, roomType: 'Лекционная' } })
  expect(room.status()).toBe(201)
  const drafts = await (await request.get('/api/planning/imports', { headers })).json()
  const draft = drafts.find((d: { name: string }) => d.name === 'Ресурсы API проверка')
  const root = `/api/planning/imports/${draft.id}`
  const before = await (await request.get(`${root}/lessons`, { headers })).json()
  const row = before.lessons[0]
  const publicBefore = await (await request.get('/api/public/version')).json()
  // Browser and page.request share the session cookie; do not log in twice.
  await page.goto('/planner')
  await page.getByLabel('Сохранённые импорты').selectOption(draft.id)
  await page.getByRole('button', { name: `Изменить импортированное занятие №${row.id}`, exact: true }).click()
  await page.getByLabel('Найти преподавателя для импортированной пары').fill(teacherName)
  await page.getByRole('button', { name: `Назначить преподавателя ${teacherName}`, exact: true }).click()
  await page.getByLabel('Найти аудиторию для импортированной пары').fill(roomName)
  await page.getByRole('button', { name: `Назначить аудиторию ${roomName}`, exact: true }).click()
  await page.locator('form').filter({ has: page.getByRole('heading', { name: `Изменение импортированного занятия №${row.id}`, exact: true }) }).screenshot({ path: '../output/playwright/imported-resource-editor.png' })
  await page.getByRole('button', { name: 'Сохранить импортированное занятие', exact: true }).click()
  await expect(page.getByText('Занятие изменено в отдельном черновике и выбрано для публикации. Исходный архив сохранён.', { exact: true })).toBeVisible()
  const after = await (await request.get(`${root}/lessons`, { headers })).json()
  expect(after.lessons[0].teacher).toBe(teacherName)
  expect(after.lessons[0].room).toBe(roomName)
  expect(after.lessons[0].source).toEqual(row.source)
  expect(after.lessons[1]).toEqual(before.lessons[1])
  expect(await (await request.get('/api/public/version')).json()).toEqual(publicBefore)
  const response = await request.post(`${root}/publication-preview`, { headers, data: { version: after.version, lessonIds: [row.id] } })
  const plan = await response.json()
  expect(plan.changed).toBe(1)
  expect(plan.changes[0].after.teacher).toBe(teacherName)
})

test('Публикация снимка: просмотр, подтверждение и публичные учебные поля', async ({ page, request }) => {
  test.skip(process.env.RUN_PUBLICATION_TEST !== '1', 'Выполняется после проверки API публикации')
  test.setTimeout(90000)
  let token = ''
  const loginDeadline = Date.now() + 65000
  while (!token) {
    const login = await page.request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
    if (login.status() === 429 && Date.now() < loginDeadline) {
      await new Promise(resolve => setTimeout(resolve, 2000))
      continue
    }
    expect(login.status(), 'Вход должен пройти после окончания окна лимита').toBe(200)
    token = (await login.json()).token
  }
  const headers = { Authorization: `Bearer ${token}` }
  const list = await (await request.get('/api/planning/imports', { headers })).json()
  const draft = list.find((d: { name: string }) => d.name === 'Публикация API проверка')
  const root = `/api/planning/imports/${draft.id}`
  const rows = await (await request.get(`${root}/lessons?page=1`, { headers })).json()
  const row = rows.lessons[0]
  const originalPublic = await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()
  const changed = await request.put(`${root}/lessons/${row.id}`, { headers, data: { version: rows.version, ...row, startsAt: '13:00', endsAt: '14:30' } })
  expect(changed.ok()).toBeTruthy()
  // Browser and page.request share the session cookie; do not log in twice.
  await page.goto('/planner')
  await page.getByLabel('Сохранённые импорты').selectOption(draft.id)
  await page.getByLabel(`Выбрать для публикации занятие №${row.id}`, { exact: true }).press('Space')
  await page.getByLabel('Показать удалённые занятия', { exact: true }).check()
  await expect(page.getByText('Найдено занятий: 0', { exact: true })).toBeVisible()
  await page.getByLabel('Показать удалённые занятия', { exact: true }).uncheck()
  await expect(page.getByLabel(`Выбрать для публикации занятие №${row.id}`, { exact: true })).toBeChecked()
  await page.getByRole('button', { name: 'Посмотреть изменения выбранных занятий', exact: true }).click()
  await expect(page.getByText('Только выбранные занятия: 1.', { exact: false })).toBeVisible()
  await expect(page.getByText('изменено: 1;', { exact: false })).toBeVisible()
  const publish = page.getByRole('button', { name: 'Подтвердить публикацию снимка', exact: true })
  await expect(publish).toBeDisabled()
  await page.getByLabel('Я проверил изменения и понимаю, что ограничения этого снимка не подтверждены.').check()
  await publish.click()
  await expect(page.getByText('Расписание опубликовано.', { exact: false })).toBeVisible()
  const popupPromise = page.waitForEvent('popup')
  await page.getByRole('link', { name: 'Открыть опубликованное расписание в новом окне' }).click()
  const publicPage = await popupPromise
  await publicPage.getByLabel('Группа', { exact: true }).fill('Импорт-группа-1')
  await publicPage.getByRole('button', { name: 'Выбрать Импорт-группа-1', exact: true }).click()
  await expect(publicPage.getByRole('note')).toContainText('Опубликован снимок источника')
  await expect(publicPage.getByRole('listitem').filter({ hasText: '10.11.2026' }).filter({ hasText: '13:00–14:30' })).toBeVisible()
  await expect(publicPage.getByText('Вид занятия: Лекция', { exact: true })).toHaveCount(2)
  await expect(publicPage.getByText('Импорт-группа-1 · п/г 1', { exact: true })).toBeVisible()
  const afterSelected = await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()
  expect(afterSelected.find((l: { id: number }) => l.id === originalPublic[1].id)).toEqual(originalPublic[1])
  // Редактирование через форму не публикует данные; версия фиксируется при открытии.
  await page.getByRole('button', { name: `Изменить импортированное занятие №${row.id}`, exact: true }).click()
  await page.getByLabel('Начало импортированного занятия', { exact: true }).fill('15:00')
  await page.getByLabel('Окончание импортированного занятия', { exact: true }).fill('16:30')
  await page.getByRole('button', { name: 'Сохранить импортированное занятие', exact: true }).click()
  await expect(page.getByText('Занятие изменено в отдельном черновике и выбрано для публикации.', { exact: false })).toBeVisible()
  expect(await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()).toEqual(afterSelected)
  await page.getByRole('button', { name: `Изменить импортированное занятие №${row.id}`, exact: true }).click()
  const fresh = await (await request.get(root, { headers })).json()
  expect((await request.put(`${root}/lessons/${row.id}`, { headers, data: { ...row, version: fresh.version, startsAt: '15:00', endsAt: '16:30' } })).ok()).toBeTruthy()
  await page.getByLabel('Начало импортированного занятия', { exact: true }).fill('17:00')
  await page.getByLabel('Окончание импортированного занятия', { exact: true }).fill('18:30')
  await page.getByRole('button', { name: 'Сохранить импортированное занятие', exact: true }).click()
  await expect(page.getByRole('alert').filter({ hasText: 'Черновик изменён другим запросом' })).toBeVisible()
  await expect(page.getByLabel('Начало импортированного занятия', { exact: true })).toHaveValue('17:00')
  await page.getByRole('button', { name: 'Отменить изменение импортированного занятия', exact: true }).click()
  await page.getByRole('button', { name: 'Обновить отчёт импорта', exact: true }).click()
  await expect(page.getByText('Отчёт пересчитан по текущим справочникам.', { exact: true })).toBeVisible()
  // Удаление общей пары затрагивает всех её участников, но требует публикации.
  await page.getByRole('button', { name: `Удалить импортированное занятие №${row.id}`, exact: true }).click()
  await page.getByRole('button', { name: 'Отменить удаление из черновика', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Подтвердить удаление из черновика', exact: true })).toHaveCount(0)
  await page.getByRole('button', { name: `Удалить импортированное занятие №${row.id}`, exact: true }).click()
  await page.getByRole('button', { name: 'Подтвердить удаление из черновика', exact: true }).click()
  await expect(page.getByText('Найдено занятий: 1', { exact: true })).toBeVisible()
  expect(await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()).toEqual(afterSelected)
  await page.getByLabel('Показать удалённые занятия', { exact: true }).check()
  await page.getByRole('button', { name: `Восстановить импортированное занятие №${row.id}`, exact: true }).click()
  await expect(page.getByText('Найдено занятий: 0', { exact: true })).toBeVisible()
  await page.getByLabel('Показать удалённые занятия', { exact: true }).uncheck()
  await expect(page.getByText('Найдено занятий: 2', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: `Удалить импортированное занятие №${row.id}`, exact: true }).click()
  await page.getByRole('button', { name: 'Подтвердить удаление из черновика', exact: true }).click()
  await expect(page.getByText('Найдено занятий: 1', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Посмотреть изменения выбранных занятий', exact: true }).click()
  await expect(page.getByText('удалено: 1;', { exact: false })).toBeVisible()
  await page.getByLabel('Я проверил изменения и понимаю, что ограничения этого снимка не подтверждены.').check()
  await page.getByRole('button', { name: 'Подтвердить публикацию снимка', exact: true }).click()
  await expect(page.getByText('Расписание опубликовано.', { exact: false })).toBeVisible()
  const remaining = await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()
  expect(remaining).toEqual([originalPublic[1]])
  expect(await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-2'))).json()).toEqual([])
  // Восстанавливаем через тот же экран и выборочно публикуем обратно.
  await page.getByLabel('Показать удалённые занятия', { exact: true }).check()
  await page.getByRole('button', { name: `Восстановить импортированное занятие №${row.id}`, exact: true }).click()
  await expect(page.getByText('Найдено занятий: 0', { exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'Посмотреть изменения выбранных занятий', exact: true }).click()
  await expect(page.getByText('Добавлено: 1;', { exact: false })).toBeVisible()
  await page.getByLabel('Я проверил изменения и понимаю, что ограничения этого снимка не подтверждены.').check()
  await page.getByRole('button', { name: 'Подтвердить публикацию снимка', exact: true }).click()
  await expect(page.getByText('Расписание опубликовано.', { exact: false })).toBeVisible()
  expect((await (await request.get('/api/public/schedule?group=' + encodeURIComponent('Импорт-группа-1'))).json()).length).toBe(2)
})
