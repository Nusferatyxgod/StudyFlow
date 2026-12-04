import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'

const teacherPassword = process.env.RADAR_TEACHER_PASSWORD
test.skip(!teacherPassword, 'Запускается только на стенде с тестовой учёткой преподавателя')

test('ДЗ преподавателя попадает в Radar и отметка видна только своему студенту', async ({ browser, page, request }) => {
  const title = 'ДЗ по ООП ' + randomUUID().slice(0, 8)
  const studentLogin = 'radar-ci-' + randomUUID().slice(0, 8)
  const studentPassword = 'radar-ci-password-' + randomUUID()
  const group = 'ВИС31'
  const route = '/api/radar/group-assignments'
  const auth = async (login: string, password: string) => {
    const response = await request.post('/api/auth/login', { data: { login, password } })
    expect(response.status()).toBe(200)
    return { Authorization: 'Bearer ' + (await response.json()).token }
  }
  expect((await request.post('/api/auth/register', { data: { login: studentLogin, password: studentPassword, displayName: 'Студент проверки ДЗ' } })).status()).toBe(201)
  const headers = await auth(studentLogin, studentPassword)
  const other = await auth('student', process.env.STUDENT_PASSWORD!)
  const teacher = await auth('prep-demo', teacherPassword!)
  await page.goto('/student')
  await page.getByLabel('Логин', { exact: true }).fill('prep-demo')
  await page.getByLabel('Пароль', { exact: true }).fill(teacherPassword!)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByLabel('Название', { exact: true }).fill(title)
  await page.getByLabel('Что нужно сделать').fill('Объяснить virtual на примере.')
  await page.getByRole('button', { name: 'Проверить нагрузку', exact: true }).click()
  await expect(page.getByText('с новым ДЗ', { exact: false })).toBeVisible()
  const publish = page.waitForResponse(response => response.url().endsWith('/api/radar/teacher/assignments') &&
    response.request().method() === 'POST')
  await page.getByRole('button', { name: 'Опубликовать ДЗ', exact: true }).click()
  const created = await publish
  expect(created.status()).toBe(201)
  const { id, dueDate } = await created.json()
  try {
    expect((await request.put('/api/auth/student-preferences', { headers, data: { group: 'ДРУГАЯ' } })).status()).toBe(200)
    expect((await request.put(route + '/' + id + '/progress', { headers, data: { completed: true } })).status()).toBe(404)
    expect((await request.put('/api/auth/student-preferences', { headers, data: { group } })).status()).toBe(200)
    expect((await request.put('/api/auth/student-preferences', { headers: other, data: { group } })).status()).toBe(200)
    expect((await request.delete('/api/radar/teacher/assignments/' + id, { headers })).status()).toBe(403)

    const ctx = await browser.newContext({ viewport: { width: 393, height: 860 } })
    try {
      const pupil = await ctx.newPage()
      await pupil.goto('/student')
      await pupil.getByLabel('Логин', { exact: true }).fill(studentLogin)
      await pupil.getByLabel('Пароль', { exact: true }).fill(studentPassword)
      await pupil.getByRole('button', { name: 'Войти', exact: true }).click()
      const radar = pupil.getByRole('region', { name: 'Deadline Radar', exact: true })
      const assignment = radar.locator('li').filter({ hasText: title })
      await expect(assignment).toBeVisible()
      await expect(assignment.locator('time')).toHaveAttribute('datetime', dueDate)
      await expect(assignment.getByRole('button', { name: /Изменить|Удалить/ })).toHaveCount(0)
      await assignment.getByRole('button', { name: /Отметить выполненным/ }).click()
      await expect(assignment).toHaveCount(0)
      await pupil.reload()
      await radar.getByRole('button', { name: 'Выполнено', exact: true }).click()
      await expect(assignment).toBeVisible()
      const otherResponse = await request.get(route, { headers: other })
      expect(otherResponse.ok()).toBeTruthy()
      expect((await otherResponse.json()).find((row: { id: number }) => row.id === id)).toMatchObject({ title, dueDate, completed: false })
      await assignment.getByRole('button', { name: /Снять отметку/ }).click()
      await expect(assignment).toHaveCount(0)
      await radar.getByRole('button', { name: '7 дней', exact: true }).click()
      await expect(assignment).toBeVisible()
    } finally { await ctx.close() }
  } finally {
    expect((await request.delete('/api/radar/teacher/assignments/' + id, { headers: teacher })).status()).toBe(204)
    await request.put('/api/auth/student-preferences', { headers: other, data: { group: null } })
  }
})
