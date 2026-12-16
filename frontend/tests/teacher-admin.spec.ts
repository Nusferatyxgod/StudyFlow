import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext, type Locator } from '@playwright/test'

const root = '/api/auth'
const adminPath = root + '/admin/teachers'

test.skip(process.env.RUN_TEACHER_ADMIN_TEST !== '1', 'Requires an isolated test stack with an explicitly bootstrapped admin.')
test.use({ trace: 'off', screenshot: 'off', video: 'off' })

function password(key: string) {
  const value = process.env[key]
  if (!value) throw new Error('Missing isolated test fixture: ' + key)
  return value
}
async function fillSecret(field: Locator, secret: string) {
  try { await field.fill(secret) } catch { throw new Error('Password field unavailable') }
}
async function login(request: APIRequestContext, login: string, password: string, role: string) {
  const response = await request.post(root + '/login', { data: { login, password } })
  expect(response.status(), 'login status for ' + role).toBe(200)
  const { token, user } = await response.json() as { token: string; user: { id: number; role: string } }
  expect(user.role).toBe(role)
  return { headers: { Authorization: 'Bearer ' + token }, id: user.id }
}
const scopes = (request: APIRequestContext, headers: Record<string, string>) =>
  request.get(root + '/teaching-scopes', { headers })

test('Учётные записи и живые назначения: регистрация, права, БД и кабинет', async ({ request, page, baseURL }) => {
  expect(new URL(baseURL!).hostname).toMatch(/^(?:127\.0\.0\.1|localhost)$/)
  const suffix = randomUUID().slice(0, 10)
  const student = 'qa-student-' + suffix + '@campus.example'
  const createdTeacher = 'qa-teacher-' + suffix
  const teacherName = 'Преподаватель ' + suffix
  const studentPass = randomUUID()
  const teacherPass = randomUUID()
  const adminPass = password('ADMIN_QA_PASS')
  const first = { group: 'ВИС31', subject: 'Алгоритмы' }
  const next = { group: 'ВИС32', subject: 'ООП' }

  expect((await request.get(adminPath)).status()).toBe(401)
  expect((await request.post(root + '/register', { data: { login: student, password: studentPass, displayName: 'Тестовый Студент', role: 'admin' } })).status()).toBe(201)
  expect((await request.post(root + '/register', { data: { login: student.toUpperCase(), password: studentPass, displayName: 'Тестовый Дубликат', role: 'teacher' } })).status()).toBe(409)
  expect((await request.post(root + '/login', { data: { login: student, password: 'bad-password' } })).status()).toBe(401)
  const learner = await login(request, student, studentPass, 'student')
  const dispatcher = await login(request, 'dispatcher', password('DISPATCHER_PASSWORD'), 'dispatcher')
  const admin = await login(request, 'admin', adminPass, 'admin')
  for (const denied of [learner, dispatcher]) {
    expect((await request.get(adminPath, denied)).status()).toBe(403)
    expect((await request.post(adminPath, { headers: denied.headers, data: { login: createdTeacher, password: teacherPass, displayName: teacherName, scopes: [first] } })).status()).toBe(403)
    expect((await scopes(request, denied.headers)).status()).toBe(403)
  }
  expect((await request.put(adminPath + '/' + learner.id + '/scopes', { headers: admin.headers, data: { scopes: [first] } })).status()).toBe(404)

  await page.goto('/admin')
  await page.getByLabel('Логин', { exact: true }).fill('admin')
  await fillSecret(page.getByLabel('Пароль', { exact: true }), adminPass)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await expect(page.getByRole('heading', { name: 'Управление преподавателями' })).toBeVisible()
  await page.getByLabel('Имя преподавателя').fill(teacherName)
  await page.getByLabel('Логин преподавателя').fill(createdTeacher)
  await fillSecret(page.getByLabel('Пароль преподавателя'), teacherPass)
  await page.getByRole('button', { name: '+ Группа и предмет' }).click()
  await page.getByLabel('Группа 1').fill(first.group)
  await page.getByLabel('Предмет 1').fill(first.subject)
  const [createdResponse] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith(adminPath) && r.request().method() === 'POST'),
    page.getByRole('button', { name: 'Создать преподавателя' }).click(),
  ])
  expect(createdResponse.status()).toBe(201)
  const created = await createdResponse.json() as { id: number; login: string; scopes: typeof first[] }
  expect(Object.keys(created).sort()).toEqual(['displayName', 'id', 'login', 'scopes'])
  expect(created.login).toBe(createdTeacher)
  expect(created.scopes).toEqual([first])
  await expect(page.getByRole('status').filter({ hasText: 'Преподаватель создан' })).toBeVisible()
  const educator = await login(request, createdTeacher, teacherPass, 'teacher')
  expect(educator.id).toBe(created.id)
  expect((await request.get(adminPath, educator)).status()).toBe(403)
  expect((await request.put(adminPath + '/' + educator.id + '/scopes', { headers: educator.headers, data: { scopes: [] } })).status()).toBe(403)
  expect(await (await scopes(request, educator.headers)).json()).toEqual([first])

  await page.getByRole('button', { name: 'Назначения: ' + teacherName, exact: true }).click()
  await page.getByLabel('Группа 1').fill(next.group)
  await page.getByLabel('Предмет 1').fill(next.subject)
  await page.getByRole('button', { name: 'Сохранить назначения' }).click()
  await expect(page.getByRole('status').filter({ hasText: 'Назначения обновлены' })).toBeVisible()
  expect(await (await scopes(request, educator.headers)).json()).toEqual([next])
  await page.reload()
  await page.getByRole('button', { name: 'Назначения: ' + teacherName, exact: true }).click()
  await expect(page.getByLabel('Группа 1')).toHaveValue(next.group)
  await expect(page.getByLabel('Предмет 1')).toHaveValue(next.subject)

  await page.getByRole('button', { name: 'Убрать назначение 1' }).click()
  await page.getByRole('button', { name: 'Сохранить назначения' }).click()
  await expect(page.getByRole('status').filter({ hasText: 'Назначения обновлены' })).toBeVisible()
  expect(await (await scopes(request, educator.headers)).json()).toEqual([])
  expect((await request.post(root + '/logout', educator)).status()).toBe(204)
  expect((await scopes(request, educator.headers)).status()).toBe(401)
  await page.getByRole('button', { name: 'Выйти', exact: true }).click()

  await page.goto('/admin')
  await page.getByLabel('Логин', { exact: true }).fill(createdTeacher)
  await fillSecret(page.getByLabel('Пароль', { exact: true }), teacherPass)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await expect(page).toHaveURL(/\/student$/)
  await expect(page.getByRole('heading', { name: 'Кабинет преподавателя' })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Управление преподавателями' })).toHaveCount(0)
})
