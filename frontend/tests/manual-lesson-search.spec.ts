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

for (const width of [393, 1366]) {
  test(`ошибка подбора заметна без прокрутки, экран ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 800 })
    await page.emulateMedia({ colorScheme: 'dark', reducedMotion: 'reduce' })
    let queries = 0
    await page.route('**/api/**', route => {
      const path = new URL(route.request().url()).pathname
      if (path === '/api/auth/resume') return route.fulfill({ json: {
        token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
      } })
      if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 1, name: 'ВИС11' }] })
      if (path === '/api/catalog/subjects') return route.fulfill({ json: [{ id: 2, name: 'лаб Информатика' }] })
      if (path === '/api/planning/suggestions') {
        queries++
        return route.fulfill({ status: 400, json: {
          message: 'Слишком много сочетаний для полной проверки занятости. Сократите число интервалов.',
        } })
      }
      if (path === '/api/public/version') return route.fulfill({ json: { revision: 1 } })
      return route.fulfill({ json: [] })
    })
    await page.goto('/planner')
    await page.getByText('Создание занятий вручную', { exact: true }).click()
    await chooseCatalogOption(page, 'Группа занятия', 'ВИС11')
    await chooseCatalogOption(page, 'Дисциплина занятия', 'лаб Информатика')
    await page.getByLabel('Дата занятия').fill('2026-12-07')
    const intervals = page.getByLabel('Интервалы через запятую')
    const find = page.getByRole('button', { name: 'Найти варианты' })
    const status = page.getByRole('complementary', { name: 'Статус составителя' })
    const error = status.getByRole('alert')
    const close = page.getByRole('button', { name: 'Закрыть сообщение составителя' })
    await intervals.fill('14:15')
    await find.scrollIntoViewIfNeeded()
    const scrollBefore = await page.evaluate(() => window.scrollY)
    await find.click()
    await expect(error).toContainText('Укажите интервалы через запятую')
    await expect(error).toBeInViewport({ ratio: 1 })
    expect(await status.evaluate(el => el.getBoundingClientRect().top)).toBeLessThan(20)
    expect(await page.evaluate(() => window.scrollY)).toBe(scrollBefore)
    expect(queries).toBe(0)
    await close.click()
    await expect(error).toHaveCount(0)
    await intervals.fill('14:15-17:50')
    await find.click()
    await expect(error).toContainText('Это не значит, что всё занято')
    await expect(error).toBeInViewport({ ratio: 1 })
    expect(queries).toBe(1)
  })
}

test('карточка черновика заполняет форму публикации; статус закреплён и ничего не публикуется без подтверждения', async ({ page }) => {
  const draft = { groupId: 1, subjectId: 2, teacherId: 3, roomId: 4, equipmentIds: [5], date: '2026-12-08', startsAt: '14:15:00', endsAt: '15:50:00' }
  let release: () => void = () => {}
  const pause = new Promise<void>(resolve => { release = resolve })
  let preview: unknown
  let posted: unknown
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер', id: 1 },
    } })
    if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 1, name: 'ВИС11' }] })
    if (path === '/api/catalog/subjects') return route.fulfill({ json: [{ id: 2, name: 'Информатика' }] })
    if (path === '/api/catalog/teachers') return route.fulfill({ json: [{ id: 3, name: 'Атаян', subjectIds: [2] }] })
    if (path === '/api/catalog/rooms') return route.fulfill({ json: [{ id: 4, name: '-8-538' }] })
    if (path === '/api/catalog/equipment') return route.fulfill({ json: [{ id: 5, name: 'ПК' }] })
    if (path === '/api/planning/lessons') return route.fulfill({ json: [{ id: 2, input: draft }] })
    if (path === '/api/public/version') return route.fulfill({ json: { revision: 3 } })
    if (path === '/api/planning/published-lessons') {
      await pause
      return route.fulfill({ json: { revision: 3, rows: [], cancelled: [] } })
    }
    if (path === '/api/planning/published-changes/preview') {
      preview = route.request().postDataJSON()
      return route.fulfill({ json: { revision: 3, warnings: [] } })
    }
    if (path === '/api/planning/published-changes/confirm') {
      posted = route.request().postDataJSON()
      return route.fulfill({ json: { revision: 4, message: 'Пара добавлена в расписание.' } })
    }
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Создание занятий вручную', { exact: true }).click()
  await page.getByRole('button', { name: 'Подготовить публикацию пары' }).click()
  const status = page.getByRole('complementary', { name: 'Статус составителя' })
  await expect(status).toContainText('Подготавливаем публикацию пары из черновика…')
  expect(posted).toBeUndefined()
  release()
  const editor = page.getByRole('region', { name: 'Добавление пары' })
  await expect(editor.getByRole('heading')).toBeFocused()
  await expect(editor.getByRole('combobox', { name: 'Аудитория добавляемой пары' })).toHaveValue('-8-538')
  await expect(editor.getByRole('checkbox', { name: 'ПК', exact: true })).toBeChecked()
  await page.getByRole('button', { name: 'Посмотреть: добавление пары' }).click()
  await expect.poll(() => preview).toEqual({ revision: 3, operation: 'add', lesson: { ...draft, startsAt: '14:15', endsAt: '15:50' } })
  expect(posted).toBeUndefined()
  await page.getByRole('button', { name: 'Подтвердить: добавление пары' }).click()
  await expect(status).toContainText('Пара добавлена в расписание.')
  expect(posted).toEqual(preview)
  await expect(page.getByText('Занятия в черновике: 1')).toBeVisible()
})
