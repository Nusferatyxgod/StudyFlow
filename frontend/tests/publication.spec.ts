import { expect, test } from '@playwright/test'

test('Публикация снимка: просмотр, подтверждение и публичные учебные поля', async ({ page, request }) => {
  test.skip(process.env.RUN_PUBLICATION_TEST !== '1', 'Выполняется после проверки API публикации')
  test.setTimeout(90000)
  let token = ''
  const loginDeadline = Date.now() + 65000
  while (!token) {
    const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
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
  const changed = await request.put(`${root}/lessons/${row.id}`, { headers, data: { version: rows.version, ...row, startsAt: '13:00', endsAt: '14:30' } })
  expect(changed.ok()).toBeTruthy()
  await page.goto('/')
  await page.getByRole('button', { name: 'Справочники и вход', exact: true }).click()
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByRole('button', { name: 'Планирование', exact: true }).click()
  await page.getByLabel('Сохранённые импорты').selectOption(draft.id)
  await page.getByRole('button', { name: 'Посмотреть изменения публикации', exact: true }).click()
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
  await expect(publicPage.getByText('05.10.2026 · 13:00–14:30', { exact: true })).toBeVisible()
  await expect(publicPage.getByText('Вид занятия: Лекция', { exact: true })).toHaveCount(2)
  await expect(publicPage.getByText('Импорт-группа-1 · п/г 1', { exact: true })).toBeVisible()
})
