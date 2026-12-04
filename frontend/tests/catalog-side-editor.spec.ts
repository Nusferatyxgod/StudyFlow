import { expect, test, type Page } from '@playwright/test'

async function openCatalog(page: Page, lastPage = false) {
  const teachers = Array.from({ length: 40 }, (_, index) => ({
    id: index + 1, name: 'Преподаватель ' + (index + 1), subjectIds: index === 0 ? [1000] : [],
  }))
  const subjects = Array.from({ length: 1000 }, (_, index) => ({
    id: index + 1, name: 'Тестовая дисциплина ' + (index + 1), code: 'QA-' + (index + 1),
    teacherIds: index === 999 ? [1] : [],
  }))
  let failedSave = false
  await page.route('**/api/**', async route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    if (path === '/api/auth/resume') {
      return route.fulfill({ json: { token: 'drawer-test', user: { id: 1, login: 'dispatcher', displayName: 'Диспетчер', role: 'dispatcher' } } })
    }
    if (path === '/api/catalog/subjects/1000' && request.method() === 'PUT') {
      if (!failedSave) {
        failedSave = true
        return route.fulfill({ status: 409, json: { message: 'Проверьте тестовую ошибку сохранения.' } })
      }
      subjects[999] = { ...subjects[999], ...request.postDataJSON() }
      return route.fulfill({ json: subjects[999] })
    }
    if (path === '/api/catalog/subjects') return route.fulfill({ json: subjects })
    if (path === '/api/catalog/teachers') return route.fulfill({ json: teachers })
    return route.fulfill({ json: [] })
  })
  await page.goto('/catalog')
  await page.getByRole('button', { name: 'Дисциплины', exact: true }).click()
  const search = page.getByLabel('Поиск в справочнике')
  await expect(page.getByText('Найдено: 1000 из 1000', { exact: false })).toBeVisible()
  if (lastPage) {
    const next = page.getByRole('button', { name: 'Следующие записи справочника' })
    for (let i = 0; i < 39; i++) await next.click()
    await expect(page.getByText('страница 40 из 40', { exact: false })).toBeVisible()
  } else await search.fill('QA-1000')
  const edit = page.getByRole('button', { name: 'Изменить Тестовая дисциплина 1000', exact: true })
  await edit.scrollIntoViewIfNeeded()
  return { search, edit }
}

test('редактирование дисциплины в правой панели не сдвигает список из 1000 записей', async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 900 })
  const { edit, search } = await openCatalog(page, true)
  const before = await page.evaluate(() => window.scrollY)
  expect(before).toBeGreaterThan(300)
  await edit.click()
  const dialog = page.getByRole('dialog', { name: 'Изменение записи' })
  await expect(dialog.getByLabel('Название', { exact: true })).toBeFocused()
  await expect(page.getByLabel('Поиск преподавателя', { exact: true })).toHaveCount(1)
  await page.getByLabel('Поиск преподавателя', { exact: true }).fill('Преподаватель 1')
  await expect(dialog.getByLabel('Преподаватель 1', { exact: true })).toBeChecked()
  expect(await page.evaluate(() => window.scrollY)).toBe(before)
  const box = await dialog.boundingBox()
  expect(box!.x).toBeGreaterThan(700)
  expect(box!.x + box!.width).toBeCloseTo(1366)
  await page.keyboard.press('Escape')
  await expect(dialog).toHaveCount(0)
  await expect(edit).toBeFocused()
  expect(await page.evaluate(() => window.scrollY)).toBe(before)

  await edit.click()
  const title = dialog.getByLabel('Название', { exact: true })
  await title.fill('')
  await dialog.getByRole('button', { name: 'Сохранить' }).click()
  await expect(dialog).toBeVisible()
  await expect(title).toBeFocused()
  await title.fill('Тестовая дисциплина обновлена')
  await dialog.getByRole('button', { name: 'Сохранить' }).click()
  await expect(dialog.getByRole('alert')).toHaveText('Проверьте тестовую ошибку сохранения.')
  await expect(title).toHaveValue('Тестовая дисциплина обновлена')
  await dialog.getByRole('button', { name: 'Сохранить' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(search).toHaveValue('')
  await expect(page.getByText('страница 40 из 40', { exact: false })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Тестовая дисциплина обновлена' })).toBeVisible()
})

test('редактор дисциплины прокручивается отдельно на телефоне', async ({ page }) => {
  await page.setViewportSize({ width: 393, height: 780 })
  const { edit } = await openCatalog(page)
  await edit.click()
  const dialog = page.getByRole('dialog', { name: 'Изменение записи' })
  await expect(dialog).toBeVisible()
  const box = await dialog.boundingBox()
  expect(box!.width).toBeCloseTo(393)
  expect(box!.height).toBeCloseTo(780)
  const body = dialog.locator('.catalog-editor__body')
  expect(await body.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true)
  await body.evaluate(element => { element.scrollTop = element.scrollHeight })
  expect(await body.evaluate(element => element.scrollTop)).toBeGreaterThan(0)
  const save = await dialog.getByRole('button', { name: 'Сохранить' }).boundingBox()
  expect(save!.y + save!.height).toBeLessThan(780)
  await dialog.getByRole('button', { name: 'Отмена' }).click()
  await expect(dialog).toHaveCount(0)
  await expect(edit).toBeFocused()
})
