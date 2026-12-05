import { expect, test } from '@playwright/test'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

for (const width of [393, 1366]) {
  test(`импорт расписания занимает одну строку до раскрытия, экран ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 })
    await page.emulateMedia({ colorScheme: 'dark', reducedMotion: 'reduce' })
    await page.route('**/api/**', route => {
      const path = new URL(route.request().url()).pathname
      if (path === '/api/auth/resume') return route.fulfill({ json: {
        token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
      } })
      if (path === '/api/public/version') return route.fulfill({ json: { revision: 1 } })
      if (path === '/api/planning/imports') return route.fulfill({ json: [{ id: 'existing', name: 'Пробный импорт', state: 'draft', version: 1 }] })
      return route.fulfill({ json: [] })
    })
    await page.goto('/planner')
    const section = page.locator('#schedule-import')
    const summary = section.getByText('Импорт и экспорт', { exact: true })
    const excel = section.getByLabel('Файл расписания Excel')
    const json = section.getByLabel('Папка снимка JSON 0.1')
    const saved = section.getByLabel('Сохранённые импорты')
    await expect(summary).toBeVisible()
    await expect(section).not.toHaveAttribute('open', '')
    expect((await section.boundingBox())!.height).toBeLessThan(80)
    await expect(excel).toBeHidden()
    await expect(json).toBeHidden()
    await expect(saved).toBeHidden()
    await summary.click()
    await expect(excel).toBeHidden()
    await expect(json).toBeHidden()
    await expect(saved).toBeVisible()
    await expect(saved.getByRole('option', { name: /Пробный импорт/ })).toHaveCount(1)
    const jsonSummary = section.getByText('Загрузить расписание из JSON', { exact: true })
    await jsonSummary.click()
    await expect(json).toBeVisible()
    await expect(excel).toBeHidden()
    await expect(section.getByRole('button', { name: 'Предварительный просмотр JSON' })).toBeDisabled()
    await jsonSummary.click()
    await section.getByText('Загрузить расписание из Excel', { exact: true }).click()
    await expect(excel).toBeVisible()
    await expect(json).toBeHidden()
    await summary.click()
    await expect(excel).toBeHidden()
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  })
}
