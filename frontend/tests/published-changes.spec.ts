import { expect, test } from '@playwright/test'
import type { Page } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

async function open(page: Page) {
  const calls: { action: string; payload: unknown }[] = []
  const pairs = [
    { id: 721, subject: 'Алгоритмы', teacher: 'Преподаватель', room: '201', date: '2026-12-10', startsAt: '09:00', endsAt: '10:30' },
    { id: 722, subject: 'Практика', teacher: 'Другой', room: '202', date: '2026-12-11', startsAt: '12:00', endsAt: '13:30' },
  ]
  await page.route('**/api/**', route => {
    const req = route.request()
    const { pathname, searchParams } = new URL(req.url())
    if (pathname === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
    } })
    if (pathname === '/api/catalog/groups') return route.fulfill({ json: [{ id: 3010, name: 'ВИС31' }, { id: 3011, name: 'ВИС32' }] })
    if (pathname === '/api/catalog/rooms') return route.fulfill({ json: [{ id: 10, name: 'Аудитория 201' }] })
    if (pathname === '/api/catalog/subjects') return route.fulfill({ json: [{ id: 20, name: 'Математика' }, { id: 21, name: 'Дизайн' }] })
    if (pathname === '/api/catalog/teachers') return route.fulfill({ json: [
      { id: 30, name: 'Иванова', subjectIds: [20] }, { id: 31, name: 'Соколов', subjectIds: [21] },
    ] })
    if (pathname === '/api/public/version') return route.fulfill({ json: { revision: 42 } })
    if (pathname === '/api/public/schedule') return route.fulfill({ json: [pairs[searchParams.get('group') === 'ВИС32' ? 1 : 0]] })
    if (pathname === '/api/planning/published-lessons') return route.fulfill({ json: {
      revision: 42, rows: [pairs[searchParams.get('group') === 'ВИС32' ? 1 : 0]], cancelled: [],
    } })
    if (req.method() === 'POST' || req.method() === 'PUT' || req.method() === 'DELETE') {
      calls.push({ action: pathname, payload: req.postDataJSON() })
      if (pathname.endsWith('/preview')) return route.fulfill({ json: { revision: 42, warnings: ['Тестовое предупреждение'] } })
      if (pathname.endsWith('/confirm')) return route.fulfill({ json: { revision: 43, message: 'Изменение опубликовано.' } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Перенести опубликованную пару', { exact: true }).click()
  await chooseCatalogOption(page, 'Группа опубликованной пары', 'ВИС31')
  await page.getByLabel('Текущая дата пары').fill('2026-12-10')
  await page.getByRole('button', { name: 'Найти пары', exact: true }).click()
  await expect(page.getByRole('button', { name: 'Перенести пару', exact: true })).toHaveCount(1)
  return calls
}

const previewPath = '/api/planning/published-changes/preview'
const confirmPath = '/api/planning/published-changes/confirm'

test('добавление публикует только выбранную пару и требует предпросмотр', async ({ page }) => {
  const calls = await open(page)
  await page.getByRole('button', { name: 'Добавить пару на эту дату' }).click()
  await expect(page.getByRole('combobox', { name: 'Преподаватель добавляемой пары' })).toBeDisabled()
  await chooseCatalogOption(page, 'Дисциплина добавляемой пары', 'Математика')
  await page.getByRole('combobox', { name: 'Преподаватель добавляемой пары' }).fill('Соколов')
  await expect(page.getByText('Ничего не найдено.')).toBeVisible()
  await chooseCatalogOption(page, 'Преподаватель добавляемой пары', 'Иванова')
  await chooseCatalogOption(page, 'Аудитория добавляемой пары', 'Аудитория 201')
  await expect(page.getByLabel('Дата добавляемой пары')).toHaveValue('2026-12-10')
  await expect(page.getByText('В справочнике пока нет оборудования.', { exact: false })).toBeVisible()
  await page.getByRole('button', { name: 'Посмотреть: добавление пары' }).click()
  const payload = { revision: 42, operation: 'add', lesson: { groupId: 3010, subjectId: 20, teacherId: 30, roomId: 10,
    date: '2026-12-10', startsAt: '09:00', endsAt: '10:30', equipmentIds: [] } }
  await expect(page.getByRole('group', { name: 'Подтверждение точечной правки' })).toContainText('Будет добавлена пара: Математика')
  expect(calls).toEqual([{ action: previewPath, payload }])
  const capacityOverride = page.getByRole('checkbox', { name: /подтверждаю: я проверил, что мест хватит/ })
  await expect(capacityOverride).not.toBeChecked()
  await capacityOverride.check()
  await expect(page.getByRole('button', { name: 'Подтвердить: добавление пары' })).toHaveCount(0)
  await page.getByRole('button', { name: 'Посмотреть: добавление пары' }).click()
  await page.getByRole('button', { name: 'Подтвердить: добавление пары' }).click()
  await expect(page.getByText('Изменение опубликовано.')).toBeVisible()
  const capacityPayload = { ...payload, allowUnknownCapacity: true }
  expect(calls).toEqual([{ action: previewPath, payload }, { action: previewPath, payload: capacityPayload },
    { action: confirmPath, payload: capacityPayload }])
})

test('отмена одной пары показывает последствия и не выполняется по клику на предпросмотр', async ({ page }) => {
  const calls = await open(page)
  const payload = { revision: 42, operation: 'remove', lessonId: 721 }
  await page.getByRole('button', { name: 'Отменить пару', exact: true }).click()
  await page.getByRole('button', { name: 'Посмотреть: отмена пары' }).click()
  await expect(page.getByRole('group', { name: 'Подтверждение точечной правки' })).toContainText('будет отменена только эта пара')
  await page.getByRole('button', { name: 'Не менять расписание' }).click()
  await expect(page.getByRole('button', { name: 'Подтвердить: отмена пары' })).toHaveCount(0)
  expect(calls).toEqual([{ action: previewPath, payload }])
  await page.getByRole('button', { name: 'Отменить пару', exact: true }).click()
  await page.getByRole('button', { name: 'Посмотреть: отмена пары' }).click()
  await page.getByRole('button', { name: 'Подтвердить: отмена пары' }).click()
  await expect(page.getByText('Изменение опубликовано.')).toBeVisible()
  expect(calls).toEqual([{ action: previewPath, payload }, { action: previewPath, payload }, { action: confirmPath, payload }])
})

test('если доставка не подтверждена, можно повторить её без повторной отмены', async ({ page }) => {
  await open(page)
  await page.route('**/api/planning/published-changes/confirm', route => route.fulfill({
    status: 503, json: { message: 'Повторите доставку из истории публикаций.' },
  }))
  await page.route('**/api/planning/publications', route => route.fulfill({ json: [
    { revision: 43, delivered: false, createdAt: '2026-12-10T09:00:00Z' },
  ] }))
  await page.getByRole('button', { name: 'Отменить пару', exact: true }).click()
  await page.getByRole('button', { name: 'Посмотреть: отмена пары' }).click()
  await page.getByRole('button', { name: 'Подтвердить: отмена пары' }).click()
  await expect(page.getByText('Повторите доставку из истории публикаций.').first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Подтвердить: отмена пары' })).toHaveCount(0)
  await page.getByText('Создание занятий вручную', { exact: true }).click()
  await expect(page.getByRole('button', { name: 'Повторить доставку №43' })).toBeVisible()
})

test('обмен датами и временем между двумя парами находит вторую в другой группе', async ({ page }) => {
  const calls = await open(page)
  const payload = { revision: 42, operation: 'swap', lessonId: 721, otherLessonId: 722 }
  await page.getByRole('button', { name: 'Обменять с другой парой' }).click()
  await expect(page.getByRole('button', { name: 'Посмотреть: обмен двух пар' })).toBeDisabled()
  await chooseCatalogOption(page, 'Группа второй пары', 'ВИС32')
  await page.getByLabel('Дата второй пары').fill('2026-12-11')
  await page.getByRole('button', { name: 'Найти вторую пару' }).click()
  await page.getByRole('button', { name: 'Выбрать второй: Практика · 12:00' }).click()
  await page.getByRole('button', { name: 'Посмотреть: обмен двух пар' }).click()
  const preview = page.getByRole('group', { name: 'Подтверждение точечной правки' })
  await expect(preview).toContainText('Алгоритмы: 10.12.2026 · 09:00–10:30 → 11.12.2026 · 12:00–13:30')
  await expect(preview).toContainText('Практика: 11.12.2026 · 12:00–13:30 → 10.12.2026 · 09:00–10:30')
  expect(calls).toEqual([{ action: previewPath, payload }])
  await page.getByRole('button', { name: 'Подтвердить: обмен двух пар' }).click()
  await expect(page.getByText('Изменение опубликовано.')).toBeVisible()
  expect(calls).toEqual([{ action: previewPath, payload }, { action: confirmPath, payload }])
})
