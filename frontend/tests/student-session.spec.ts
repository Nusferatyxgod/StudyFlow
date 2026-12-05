import { expect, test } from '@playwright/test'

test.skip(process.env.RUN_STUDENT_REGISTRATION_TEST !== '1' || process.env.GITHUB_ACTIONS !== 'true', 'Только изолированный стенд GitHub Actions')

test('Запомненная сессия восстанавливается из cookie и завершается выходом', async ({ browser, page }) => {
  await page.goto('/student')
  await page.getByLabel('Логин', { exact: true }).fill('student')
  await page.getByLabel('Пароль', { exact: true }).fill(process.env.STUDENT_PASSWORD!)
  await page.getByRole('checkbox', { name: 'Запомнить меня на 30 дней' }).check()
  const response = page.waitForResponse(r => r.url().endsWith('/api/auth/login') && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  const authenticated = await response
  expect(authenticated.status()).toBe(200)
  const { token, user } = await authenticated.json()
  const cookie = (await page.context().cookies()).find(item => item.name === 'studyflow_session')
  expect(cookie).toMatchObject({ httpOnly: true, sameSite: 'Strict', path: '/api/auth' })
  expect(cookie!.expires - Date.now() / 1000).toBeGreaterThan(29 * 86400)
  expect(new Date(user.expiresAt).getTime() - Date.now()).toBeLessThanOrEqual(30 * 86400 * 1000)
  const context = await browser.newContext({ storageState: { cookies: [cookie!], origins: [] } })
  try {
    const reopened = await context.newPage()
    await reopened.goto('/student')
    await expect(reopened.getByRole('heading', { name: 'Кабинет студента' })).toBeVisible()
    await reopened.getByRole('button', { name: 'Выйти', exact: true }).click()
    await expect(reopened.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
    expect((await context.cookies()).find(item => item.name === 'studyflow_session')).toBeUndefined()
    expect((await context.request.get('/api/auth/session', { headers: { Authorization: 'Bearer ' + token } })).status()).toBe(401)
    await reopened.reload()
    await expect(reopened.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
  } finally { await context.close() }
})
