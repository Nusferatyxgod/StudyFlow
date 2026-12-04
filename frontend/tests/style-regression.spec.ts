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
