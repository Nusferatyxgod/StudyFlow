import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

test('восстановление отменённой рабочей пары требует просмотр и обрабатывает конфликт', async ({ page }) => {
  const pair = { id: 721, subject: 'Алгоритмы', teacher: 'Иванова', room: '201', date: '2026-12-10', startsAt: '09:00', endsAt: '10:30' }
  const requests: { path: string; body: unknown }[] = []
  let conflict = true
  await page.route('**/api/**', route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: { token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 } } })
    if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 3010, name: 'ВИС31' }] })
    if (path === '/api/public/version') return route.fulfill({ json: { revision: 42 } })
    if (path === '/api/planning/published-lessons') return route.fulfill({ json: { revision: 42, rows: [], cancelled: [pair] } })
    if (path.startsWith('/api/planning/published-changes/')) {
      requests.push({ path, body: request.postDataJSON() })
      if (conflict) return route.fulfill({ status: 409, json: { message: 'Преподаватель занят. Освободите время.' } })
      return route.fulfill({ json: path.endsWith('/preview') ? { revision: 42, warnings: [] } : { revision: 43, message: 'Расписание опубликовано.' } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Перенести опубликованную пару', { exact: true }).click()
  await chooseCatalogOption(page, 'Группа опубликованной пары', 'ВИС31')
  await page.getByLabel('Текущая дата пары').fill(pair.date)
  await page.getByRole('button', { name: 'Найти пары', exact: true }).click()
  const cancelled = page.getByRole('region', { name: 'Отменённые рабочие пары' })
  await expect(cancelled).toContainText('Алгоритмы')
  await cancelled.getByRole('button', { name: 'Восстановить пару', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Подтвердить: восстановление пары' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Посмотреть: восстановление пары' }).click()
  await expect(page.getByRole('alert')).toHaveText('Преподаватель занят. Освободите время.')
  await expect(page.getByRole('button', { name: 'Подтвердить: восстановление пары' })).toHaveCount(0)
  conflict = false
  await page.getByRole('button', { name: 'Посмотреть: восстановление пары' }).click()
  await expect(page.getByRole('group', { name: 'Подтверждение точечной правки' })).toContainText('Будет восстановлена пара: Алгоритмы')
  await page.getByRole('button', { name: 'Подтвердить: восстановление пары' }).click()
  await expect(page.getByText('Расписание опубликовано.')).toBeVisible()
  expect(requests).toEqual([
    { path: '/api/planning/published-changes/preview', body: { revision: 42, operation: 'restore', lessonId: 721 } },
    { path: '/api/planning/published-changes/preview', body: { revision: 42, operation: 'restore', lessonId: 721 } },
    { path: '/api/planning/published-changes/confirm', body: { revision: 42, operation: 'restore', lessonId: 721 } },
  ])
})
