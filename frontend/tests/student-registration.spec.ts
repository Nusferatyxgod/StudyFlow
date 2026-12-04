import { mkdir } from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'

test.skip(process.env.RUN_STUDENT_REGISTRATION_TEST !== '1' || process.env.GITHUB_ACTIONS !== 'true', 'Только изолированный стенд GitHub Actions')

test('Студент регистрируется, входит и не может редактировать справочники', async ({ page, request }) => {
  expect(process.env.STUDYFLOW_URL).toBeUndefined()
  const login = 'student-' + randomUUID().slice(0, 10)
  const password = 'test-pass-' + randomUUID()
  const displayName = 'Тестовый пользователь'
  const registerPath = '/api/auth/register'
  expect((await request.post(registerPath, { data: { login, displayName, password: 'short' } })).status()).toBe(400)

  await page.goto('/')
  await page.getByRole('link', { name: 'Войти' }).click()
  await page.getByRole('button', { name: 'Регистрация студента' }).click()
  await page.getByLabel('Имя', { exact: true }).fill(displayName)
  await page.getByLabel('Логин', { exact: true }).fill(login)
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByLabel('Повторите пароль').fill(password)
  await page.getByRole('button', { name: 'Создать аккаунт' }).click()
  await expect(page.getByText('Учётная запись создана. Войдите с новым паролем.')).toBeVisible()
  expect((await request.post(registerPath, { data: { login: login.toUpperCase(), displayName, password } })).status()).toBe(409)

  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Кабинет студента' })).toBeVisible()
  await expect(page).toHaveURL(/\/student$/)
  await expect(page.getByRole('link', { name: 'Справочники', exact: true })).toHaveCount(0)
  await expect(page.getByRole('button', { name: 'Открыть расписание' })).toBeVisible()
  await expect(page.getByRole('link', { name: 'Составитель', exact: true })).toHaveCount(0)
  await mkdir('../output/playwright', { recursive: true })
  await page.screenshot({ path: '../output/playwright/student-profile.png', fullPage: true })
  await page.getByRole('button', { name: 'Открыть расписание' }).click()
  await expect(page.getByRole('heading', { name: /Расписание занятий/ })).toBeVisible()

  const created = await request.post(registerPath, { data: { login: login + '-role', displayName, password, role: 'admin' } })
  expect(created.status()).toBe(201)
  const authenticated = await request.post('/api/auth/login', { data: { login: login + '-role', password } })
  expect(authenticated.status()).toBe(200)
  const { token, user } = await authenticated.json()
  expect(user.role).toBe('student')
  const headers = { Authorization: 'Bearer ' + token }
  expect((await request.post('/api/catalog/rooms', { headers, data: { name: 'Нельзя записать' } })).status()).toBe(403)
  expect((await request.get('/api/catalog/rooms', { headers })).status()).toBe(403)
  expect((await request.get('/api/planning/imports', { headers })).status()).toBe(403)
  expect((await request.post('/api/auth/logout', { headers })).status()).toBe(204)
  expect((await request.get('/api/auth/session', { headers })).status()).toBe(401)
})

test('Личный кабинет помнит группу, а личная заметка сохраняется и закрывается', async ({ page, request }) => {
  const login = 'radar-' + randomUUID().slice(0, 10)
  const password = 'radar-pass-' + randomUUID()
  const displayName = 'Студент Radar'
  expect((await request.post('/api/auth/register', { data: { login, password, displayName } })).status()).toBe(201)
  await page.setViewportSize({ width: 390, height: 844 })
  await page.goto('/student')
  await page.getByLabel('Логин', { exact: true }).fill(login)
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Deadline Radar' })).toBeVisible()
  const groups: string[] = await (await request.get('/api/public/resources?kind=groups')).json()
  const preferred = groups[0]
  expect(preferred).toBeTruthy()
  await page.getByRole('searchbox', { name: 'Моя группа' }).fill(preferred)
  await page.getByRole('button', { name: preferred, exact: true }).click()
  await expect(page.getByText('Группа ' + preferred, { exact: true })).toBeVisible()
  const notes = page.getByText('Личные заметки', { exact: true })
  await expect(page.getByRole('button', { name: '+ Задача', exact: true })).toBeHidden()
  await notes.click()
  await page.getByRole('button', { name: '+ Задача', exact: true }).click()
  await page.getByLabel('Название', { exact: true }).fill('Сдать лабу 6')
  await page.getByLabel('Предмет (необязательно)').fill('ООП')
  await page.getByRole('button', { name: 'Сохранить задачу' }).click()
  await expect(page.locator('.radar-task__title strong').filter({ hasText: /^Сдать лабу 6$/ })).toBeVisible()
  await page.reload()
  await expect(page.getByText('Группа ' + preferred, { exact: true })).toBeVisible()
  await notes.click()
  await expect(page.locator('.radar-task__title strong').filter({ hasText: /^Сдать лабу 6$/ })).toBeVisible()
  await page.getByRole('button', { name: 'Сдано Сдать лабу 6' }).click()
  await page.getByRole('button', { name: 'Сданы', exact: true }).click()
  await expect(page.locator('.radar-task__title strong').filter({ hasText: /^Сдать лабу 6$/ })).toBeVisible()
  await page.getByRole('button', { name: 'Выйти', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
  await expect(page.locator('.radar-task__title strong').filter({ hasText: /^Сдать лабу 6$/ })).toHaveCount(0)
})

test('Deadline Radar фильтрует официальные задания, а отметку можно снять', async ({ page, request }) => {
  const login = 'student'
  const password = process.env.STUDENT_PASSWORD!
  expect(password).toBeTruthy()
  const moscowToday = new Intl.DateTimeFormat('sv-SE', { timeZone: 'Europe/Moscow', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date())
  let completed = false
  let chosenGroup = ''
  await page.route('**/api/radar/group-assignments', route => route.fulfill({ json: [
    { id: 501, title: 'Проверить фильтры', group: chosenGroup, subject: 'ООП', instructions: 'Часть 1', dueDate: moscowToday, estimatedMinutes: 45, teacherName: 'Преподаватель', completed },
  ] }))
  await page.route('**/api/radar/group-assignments/501/progress', route => {
    expect(route.request().method()).toBe('PUT')
    expect(Object.keys(route.request().postDataJSON())).toEqual(['completed'])
    completed = route.request().postDataJSON().completed
    return route.fulfill({ status: 204 })
  })
  await page.goto('/student')
  await page.getByLabel('Логин', { exact: true }).fill(login)
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  const groups: string[] = await (await request.get('/api/public/resources?kind=groups')).json()
  chosenGroup = groups[0]
  const groupPicker = page.getByRole('searchbox', { name: 'Моя группа' })
  const openGroupPicker = page.getByRole('button', { name: / ▾$/ })
  await groupPicker.or(openGroupPicker).waitFor()
  if (await openGroupPicker.isVisible()) await openGroupPicker.click()
  await groupPicker.fill(chosenGroup)
  await page.getByRole('button', { name: chosenGroup, exact: true }).click()
  const radar = page.getByRole('region', { name: 'Deadline Radar' })
  const title = radar.getByText('Проверить фильтры', { exact: true })
  await radar.getByRole('button', { name: 'Сегодня', exact: true }).click()
  await expect(title).toBeVisible()
  await radar.getByRole('button', { name: /Отметить выполненным/ }).click()
  await expect(title).toHaveCount(0)
  await radar.getByRole('button', { name: 'Выполнено', exact: true }).click()
  await expect(title).toBeVisible()
  await expect(radar.getByRole('button', { name: /Изменить|Удалить/ })).toHaveCount(0)
  await page.reload()
  await radar.getByRole('button', { name: 'Выполнено', exact: true }).click()
  await expect(title).toBeVisible()
  await radar.getByRole('button', { name: /Снять отметку/ }).click()
  await expect(title).toHaveCount(0)
  await radar.getByRole('button', { name: 'Сегодня', exact: true }).click()
  await expect(title).toBeVisible()
})
