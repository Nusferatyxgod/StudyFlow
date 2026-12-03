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
  await page.getByRole('button', { name: 'Справочники и вход' }).click()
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
  await expect(page.getByText('Только просмотр')).toBeVisible()
  await expect(page.getByRole('button', { name: 'Открыть расписание' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Планирование' })).toHaveCount(0)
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
  expect((await request.get('/api/planning/imports', { headers })).status()).toBe(403)
  expect((await request.post('/api/auth/logout', { headers })).status()).toBe(204)
  expect((await request.get('/api/auth/session', { headers })).status()).toBe(401)
})
