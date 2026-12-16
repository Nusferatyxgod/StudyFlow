import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

test('опубликованную пару можно перенести без массовой публикации', async ({ page }) => {
  const pair = { id: 721, subject: 'Алгоритмы', teacher: 'Преподаватель', room: '201', date: '2026-12-10', startsAt: '09:00', endsAt: '10:30' }
  let previewRevision = 41
  const received: { method: string; path: string; body: unknown }[] = []
  await page.route('**/api/**', route => {
    const req = route.request()
    const path = new URL(req.url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
    } })
    if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 3010, name: 'ВИС31' }] })
    if (path === '/api/public/version') return route.fulfill({ json: { revision: 42 } })
    if (path === '/api/public/schedule') return route.fulfill({ json: [pair, { ...pair, id: 722, date: '2026-12-11' }] })
    if (path === '/api/planning/published-lessons') return route.fulfill({ json: { revision: 42, rows: [pair], cancelled: [] } })
    if (path === '/api/planning/published-lessons/721/move-preview') return route.fulfill({ json: { revision: previewRevision, warnings: [] } })
    if (req.method() === 'PUT' || req.method() === 'POST') {
      received.push({ method: req.method(), path, body: req.postDataJSON() })
      return route.fulfill({ json: { revision: 43 } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Перенести опубликованную пару', { exact: true }).click()
  await chooseCatalogOption(page, 'Группа опубликованной пары', 'ВИС31')
  await page.getByLabel('Текущая дата пары').fill('2026-12-10')
  await page.getByRole('button', { name: 'Найти пары', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Перенести пару', exact: true })).toHaveCount(1)
  await page.getByRole('button', { name: 'Перенести пару', exact: true }).click()
  await page.getByLabel('Новая дата').fill('2026-12-15')
  await page.getByRole('button', { name: 'Посмотреть изменение', exact: true }).click()
  await expect(page.getByText('Расписание обновилось. Повторите поиск.').first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Опубликовать перенос одной пары' })).toHaveCount(0)
  previewRevision = 42
  await page.getByRole('button', { name: 'Посмотреть изменение', exact: true }).click()
  await expect(page.getByRole('group', { name: 'Подтверждение переноса' })).toContainText('Изменится только эта пара.')
  expect(received).toHaveLength(0)
  await page.getByRole('button', { name: 'Опубликовать перенос одной пары', exact: true }).click()
  await expect(page.getByText('Пара перенесена. Остальное расписание не менялось.')).toBeVisible()
  expect(received).toEqual([{ method: 'PUT', path: '/api/planning/published-lessons/721/move',
    body: { revision: 42, date: '2026-12-15', startsAt: '09:00', endsAt: '10:30' } }])
  await page.getByText('Создание занятий вручную', { exact: true }).click()
  await expect(page.getByText('Уже есть опубликованное расписание.', { exact: false })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Подтвердить публикацию', exact: true })).toHaveCount(0)
})
