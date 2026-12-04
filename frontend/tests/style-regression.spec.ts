import { expect, test } from '@playwright/test'

for (const width of [320, 393, 1366]) {
  test('Календарь расписания остаётся доступным в тёмной теме, экран ' + width, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 })
    await page.emulateMedia({ colorScheme: 'dark', reducedMotion: 'no-preference' })
    await page.goto('/schedule')
    const access = page.getByRole('button', { name: 'Доступность', exact: true })
    await access.click()
    const settings = page.getByRole('dialog', { name: 'Доступность', exact: true })
    await expect(settings).toHaveCSS('animation-name', 'sf-enter-panel')
    await settings.getByRole('button', { name: 'Тёмная', exact: true }).click()
    await settings.getByRole('button', { name: '130%', exact: true }).click()
    await page.keyboard.press('Escape')
    await expect(access).toBeFocused()
    const calendar = page.getByRole('button', { name: 'Открыть календарь расписания' })
    await calendar.click()
    const month = page.getByRole('group', { name: 'Выбор даты расписания' })
    await expect(month).toHaveCSS('background-color', 'rgb(24, 35, 55)')
    await month.getByRole('button', { name: 'Следующий месяц' }).click()
    const date = month.locator('button[data-date]:not([data-other-month])').first()
    await expect(date).toBeVisible()
    const isoDate = await date.getAttribute('data-date')
    const result = page.waitForRequest(request => {
      const url = new URL(request.url())
      return url.pathname === '/api/public/search' && url.searchParams.get('from') === isoDate && url.searchParams.get('to') === isoDate
    })
    await date.click()
    await result
    await expect(calendar).toBeFocused()
    await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
    await page.reload()
    await expect(page.locator('html')).toHaveAttribute('data-sf-theme', 'dark')
    await expect(page.locator('html')).toHaveCSS('zoom', '1.3')
    await page.emulateMedia({ colorScheme: 'light', reducedMotion: 'reduce' })
    await access.click()
    await expect(settings).toHaveCSS('animation-name', 'none')
    await expect(page.locator('html')).toHaveAttribute('data-sf-theme', 'dark')
  })
}

test('Тёмная тема не прячет рабочие элементы трёх ролей на ПК и телефоне', async ({ browser }) => {
  const cases = [
    { login: 'student', password: process.env.STUDENT_PASSWORD, route: '/student', surface: '.student-pane' },
    { login: process.env.RADAR_TEACHER_LOGIN ?? 'prep-demo', password: process.env.RADAR_TEACHER_PASSWORD ?? process.env.PREVIEW_TEACHER,
      route: '/student', surface: '.student-pane', date: 'Срок сдачи' },
    { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD, route: '/planner', surface: '.planning-steps > div' },
  ]
  test.skip(cases.some(account => !account.password), 'Нужны пробные учётные записи всех трёх ролей')
  for (const account of cases) {
    const context = await browser.newContext({ colorScheme: 'dark', reducedMotion: 'reduce', viewport: { width: 1366, height: 900 } })
    try {
      const page = await context.newPage()
      await page.goto(account.route)
      await page.getByLabel('Логин', { exact: true }).fill(account.login)
      await page.getByLabel('Пароль', { exact: true }).fill(account.password!)
      await page.getByRole('button', { name: 'Войти', exact: true }).click()
      for (const width of [1366, 393]) {
        await page.setViewportSize({ width, height: 900 })
        await expect(page.locator(account.surface).first()).toHaveCSS('background-color', 'rgb(24, 35, 55)')
        if (account.date) {
          const button = page.getByRole('button', { name: new RegExp('^' + account.date) })
          await button.click()
          const dialog = page.getByRole('dialog', { name: account.date, exact: true })
          await expect(dialog).toHaveCSS('background-color', 'rgb(24, 35, 55)')
          await expect(dialog).toHaveCSS('animation-name', 'none')
          await page.keyboard.press('Escape')
          await expect(button).toBeFocused()
        }
      }
    } finally { await context.close() }
  }
})
