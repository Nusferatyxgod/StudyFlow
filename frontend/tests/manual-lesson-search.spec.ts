import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

test('находит занятие поиском по большому справочнику и сохраняет только выбранные ID', async ({ page }) => {
  const groups = Array.from({ length: 4_000 }, (_, i) => ({ id: i + 1, name: `Группа ${i + 1}` }))
  groups.push({ id: 8_006, name: 'ВИС-31' })
  const fixture = {
    groups,
    subjects: [{ id: 40, name: 'Базы данных', code: 'БД' }, { id: 41, name: 'Численные методы' }],
    teachers: [{ id: 48, name: 'Семёнов И. П.', subjectIds: [40] }, { id: 49, name: 'Другой преподаватель', subjectIds: [41] }],
    rooms: [{ id: 50, name: 'Аудитория 201' }],
    equipment: [],
  }
  let saved: unknown
  await page.route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
    } })
    if (path.startsWith('/api/catalog/')) return route.fulfill({ json: fixture[path.split('/').at(-1)! as keyof typeof fixture] ?? [] })
    if (path === '/api/planning/lessons' && route.request().method() === 'POST') {
      saved = route.request().postDataJSON()
      return route.fulfill({ status: 201, json: { id: 1, input: saved } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Создание занятий вручную', { exact: true }).click()
  const group = page.getByRole('combobox', { name: 'Группа занятия', exact: true })
  const groupsList = page.getByRole('listbox', { name: 'Группа занятия: результаты' })
  const teacher = page.getByRole('combobox', { name: 'Преподаватель занятия', exact: true })
  const save = page.getByRole('button', { name: 'Сохранить занятие', exact: true })
  await expect(teacher).toBeDisabled()
  await group.fill('группа')
  await expect(groupsList.getByRole('option')).toHaveCount(12)
  await expect(page.getByText('Первые 12 из 4000. Уточни запрос.')).toBeVisible()
  await group.fill('вис31')
  await expect(groupsList.getByRole('option', { name: 'ВИС-31' })).toBeVisible()
  await group.press('ArrowDown')
  await group.press('Enter')
  await expect(group).toHaveValue('ВИС-31')
  await expect(groupsList).not.toBeVisible()
  await expect(save).toBeDisabled()

  const subject = page.getByRole('combobox', { name: 'Дисциплина занятия', exact: true })
  await subject.fill('бд')
  await expect(page.getByRole('option', { name: /Базы данных/ })).toBeVisible()
  await subject.press('ArrowDown')
  await subject.press('Enter')
  await teacher.fill('другой')
  await expect(page.getByText('Ничего не найдено.')).toBeVisible()
  await teacher.fill('семенов')
  await expect(page.getByRole('option', { name: 'Семёнов И. П.' })).toBeVisible()
  await teacher.press('ArrowDown')
  await teacher.press('Enter')
  await chooseCatalogOption(page, 'Дисциплина занятия', 'Численные методы')
  await expect(teacher).toHaveValue('')
  await subject.fill('базы')
  await subject.press('ArrowDown')
  await subject.press('Enter')
  await chooseCatalogOption(page, 'Преподаватель занятия', 'Семёнов И. П.')
  await chooseCatalogOption(page, 'Аудитория занятия', 'Аудитория 201')
  await expect(page.getByRole('group', { name: 'Необходимое оборудование' })).toContainText('Оборудование не внесено в справочник.')
  await expect(page.getByRole('link', { name: 'справочники (новая вкладка)' })).toHaveAttribute('href', '/catalog')
  await page.getByLabel('Дата занятия').fill('2026-12-10')
  await save.click()
  await expect.poll(() => saved).toEqual({ groupId: 8006, teacherId: 48, subjectId: 40, roomId: 50,
    date: '2026-12-10', startsAt: '09:00', endsAt: '10:30', equipmentIds: [] })
})