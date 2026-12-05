import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

for (const width of [393, 1366]) {
  test(`выбор пар меняет интервалы только после применения, экран ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 })
    await page.emulateMedia({ colorScheme: width === 393 ? 'dark' : 'light', reducedMotion: 'reduce' })
    let queries = 0
    let requestBody: unknown
    await page.route('**/api/**', route => {
      const path = new URL(route.request().url()).pathname
      if (path === '/api/auth/resume') return route.fulfill({ json: {
        token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
      } })
      if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 1, name: 'ВИС11' }] })
      if (path === '/api/catalog/subjects') return route.fulfill({ json: [{ id: 2, name: 'Информатика' }] })
      if (path === '/api/public/version') return route.fulfill({ json: { revision: 1 } })
      if (path === '/api/planning/suggestions') {
        queries++
        requestBody = route.request().postDataJSON()
        return route.fulfill({ json: { options: [], warnings: [], qualifiedTeachers: 0, eligibleRooms: 0, notice: '' } })
      }
      return route.fulfill({ json: [] })
    })
    await page.goto('/planner')
    await page.getByText('Создание занятий вручную', { exact: true }).click()
    await chooseCatalogOption(page, 'Группа занятия', 'ВИС11')
    await chooseCatalogOption(page, 'Дисциплина занятия', 'Информатика')
    await page.getByLabel('Дата занятия').fill('2026-12-07')
    const field = page.getByLabel('Интервалы через запятую')
    const trigger = page.getByRole('button', { name: 'Выбрать пары', exact: true })
    const dialog = page.getByRole('dialog', { name: 'Выбрать пары для поиска' })
    await expect(field).toHaveValue('08:30-10:05, 10:15-11:50')
    await trigger.click()
    await expect(dialog.getByRole('checkbox')).toHaveCount(7)
    await expect(dialog.getByRole('checkbox', { name: /4-я пара.*14:15–15:50/ })).not.toBeChecked()
    await dialog.getByRole('checkbox', { name: /4-я пара/ }).check()
    await page.keyboard.press('Escape')
    await expect(dialog).not.toBeVisible()
    await expect(trigger).toBeFocused()
    await expect(field).toHaveValue('08:30-10:05, 10:15-11:50')
    await trigger.click()
    await expect(dialog.getByRole('checkbox', { name: /4-я пара/ })).not.toBeChecked()
    await dialog.getByRole('button', { name: 'Выбрать все' }).click()
    await dialog.getByRole('button', { name: 'Снять все' }).click()
    await expect(dialog.getByRole('button', { name: 'Применить' })).toBeDisabled()
    await dialog.getByRole('checkbox', { name: /5-я пара.*16:00–17:35/ }).check()
    await dialog.getByRole('checkbox', { name: /4-я пара/ }).check()
    await dialog.getByRole('button', { name: 'Применить (2)' }).click()
    await expect(dialog).not.toBeVisible()
    await expect(trigger).toBeFocused()
    await expect(field).toHaveValue('14:15-15:50, 16:00-17:35')
    expect(queries).toBe(0)
    await page.getByRole('button', { name: 'Найти варианты' }).click()
    await expect.poll(() => requestBody).toEqual({ groupId: 1, subjectId: 2, date: '2026-12-07', equipmentIds: [],
      slots: [{ startsAt: '14:15', endsAt: '15:50' }, { startsAt: '16:00', endsAt: '17:35' }] })
  })
}
