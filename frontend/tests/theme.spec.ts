import { expect, test } from '@playwright/test'

test('Тема сохраняется, следует системе и не отменяет настройки зрения', async ({ page }) => {
  await page.emulateMedia({ colorScheme: 'dark', reducedMotion: 'reduce' })
  await page.goto('/schedule')
  const root = page.locator('html')
  await expect(root).toHaveAttribute('data-sf-theme', 'dark')
  await expect(page.locator('.schedule-results')).toHaveCSS('background-color', 'rgb(24, 35, 55)')
  const button = page.getByRole('button', { name: 'Доступность', exact: true })
  await button.click()
  const panel = page.getByRole('dialog', { name: 'Доступность', exact: true })
  await expect(panel).toBeVisible()
  await expect(panel).toHaveCSS('animation-name', 'none')
  await expect(panel.getByRole('button', { name: 'Как в системе' })).toHaveAttribute('aria-pressed', 'true')
  await panel.getByRole('button', { name: 'Светлая' }).click()
  await expect(root).toHaveAttribute('data-sf-theme', 'light')
  await panel.getByRole('button', { name: '115%' }).click()
  await panel.getByRole('checkbox', { name: /Высокий контраст/ }).check()
  await page.keyboard.press('Escape')
  await expect(button).toBeFocused()
  await page.reload()
  await expect(root).toHaveAttribute('data-sf-theme', 'light')
  await expect(root).toHaveAttribute('data-sf-scale', '115')
  await expect(root).toHaveAttribute('data-sf-contrast', '')
  await button.click()
  await panel.getByRole('button', { name: 'Как в системе' }).click()
  await expect(root).toHaveAttribute('data-sf-theme', 'dark')
  await expect(page.locator('.schedule-results')).toHaveCSS('background-color', 'rgb(17, 24, 35)')
  await page.emulateMedia({ colorScheme: 'light', reducedMotion: 'reduce' })
  await expect(root).toHaveAttribute('data-sf-theme', 'light')
})


test('Тёмная тема применяется к кабинетам и составителю', async ({ browser }) => {
  const cases = [
    { login: 'student', password: process.env.STUDENT_PASSWORD, route: '/student', selector: '.student-pane' },
    { login: process.env.RADAR_TEACHER_LOGIN ?? 'prep-demo', password: process.env.RADAR_TEACHER_PASSWORD ?? process.env.PREVIEW_TEACHER, route: '/student', selector: '.student-pane' },
    { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD, route: '/planner', selector: '.planning-steps > div' },
  ]
  test.skip(cases.some(account => !account.password), 'Нужны пробные учётные записи всех трёх ролей')
  for (const account of cases) {
    const context = await browser.newContext({ colorScheme: 'dark', reducedMotion: 'reduce', viewport: { width: 393, height: 850 } })
    try {
      const page = await context.newPage()
      await page.goto(account.route)
      await page.getByLabel('Логин', { exact: true }).fill(account.login)
      await page.getByLabel('Пароль', { exact: true }).fill(account.password!)
      await page.getByRole('button', { name: 'Войти', exact: true }).click()
      await expect(page.locator(account.selector).first()).toHaveCSS('background-color', 'rgb(24, 35, 55)')
      const access = page.getByRole('button', { name: 'Доступность', exact: true })
      await access.click()
      const panel = page.getByRole('dialog', { name: 'Доступность', exact: true })
      await expect(panel).toHaveCSS('background-color', 'rgb(24, 35, 55)')
      await panel.getByRole('button', { name: '130%' }).click()
      await expect(page.locator('html')).toHaveCSS('zoom', '1.3')
      await page.keyboard.press('Escape')
      await expect(access).toBeFocused()
    } finally { await context.close() }
  }
})
