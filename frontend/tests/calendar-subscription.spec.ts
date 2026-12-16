import { expect, test } from '@playwright/test'

for (const width of [390, 1280]) {
  test('Подписка на одну группу, перенос и копирование ссылки: ' + width, async ({ page, context }) => {
    await page.setViewportSize({ width, height: 844 })
    await context.grantPermissions(['clipboard-write', 'clipboard-read'])
    const name = 'ВИС + 31&2'
    await page.addInitScript(group => localStorage.setItem('studyflow.schedule.groups', JSON.stringify([group])), name)
    await page.route('**/api/**', route => {
      const path = new URL(route.request().url()).pathname
      if (path === '/api/auth/resume') return route.fulfill({ status: 401 })
      if (path === '/api/public/version') return route.fulfill({ json: { revision: 3 } })
      if (path === '/api/public/resources') return route.fulfill({ json: [name, 'ВИС32'] })
      if (path === '/api/public/search') return route.fulfill({ json: { total: 1, lessons: [{
        id: 12, subject: 'Алгоритмы', group: name, room: '201', teacher: 'Преподаватель',
        day: '21.12.2026', date: '2026-12-21', startsAt: '12:00', endsAt: '13:35',
        movedFrom: { date: '2026-12-18', startsAt: '08:30', endsAt: '10:05' },
      }] } })
      return route.fulfill({ json: {} })
    })
    await page.goto('/schedule')
    await expect(page.getByText('Перенос · было 18.12.2026 08:30–10:05')).toBeVisible()
    await page.getByText('Подписаться на расписание').click()
    const field = page.getByLabel('Ссылка на календарь группы')
    const link = new URL(await field.inputValue())
    expect(link.origin).toBe(new URL(page.url()).origin)
    expect(link.pathname).toBe('/api/public/schedule.ics')
    expect([...link.searchParams]).toEqual([['group', name]])
    await expect(page.getByRole('link', { name: /Скачать .ics/ })).toHaveAttribute('href', link.href)
    if (['localhost', '127.0.0.1'].includes(link.hostname)) await expect(page.getByText('Только на этом компьютере.')).toBeVisible()
    await page.getByRole('button', { name: 'Скопировать ссылку' }).click()
    await expect(page.getByText('Ссылка скопирована.')).toBeVisible()
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(link.href)
    await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', { value: undefined }))
    await page.getByRole('button', { name: 'Скопировать ссылку' }).click()
    await expect(page.getByText('Скопируйте выделенную ссылку вручную.')).toBeVisible()
    await expect(field).toBeFocused()
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
    if (width > 600) {
      await page.getByLabel('Группа', { exact: true }).fill('ВИС32')
      await page.getByRole('button', { name: 'Выбрать ВИС32' }).click()
      await expect(page.getByText('Подписаться на расписание')).toHaveCount(0)
    }
  })
}
