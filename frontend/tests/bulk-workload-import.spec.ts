import { expect, test, type Page } from '@playwright/test'

const example = { row: 2, group: 'ВИС31', subject: 'ООП', kind: 'лекция', academicHours: 8, pairs: 4, teacher: 'Пример преподавателя', equipment: [] }

async function showImporter(page: Page, invalid = false) {
  let applied = false
  let applyCalls = 0
  let previewCalls = 0
  let applyBody = ''
  await page.route('**/api/**', route => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({
      json: { token: 'fixture-only', user: { id: 1, login: 'dispatcher', displayName: 'Диспетчер', role: 'dispatcher' } },
    })
    if (path.endsWith('/bulk/preview')) {
      previewCalls++
      expect(request.headers()['content-type']).toContain('multipart/form-data')
      expect(request.postData()).toContain('filename="test-workload.json"')
      expect(request.postData()).toContain('2027-02-01')
      return route.fulfill({ json: invalid
        ? { items: [{ ...example, errors: [] }, { ...example, row: 6, teacher: 'Неизвестный', errors: ['Преподаватель не найден в справочнике.'] }], validCount: 1, errorCount: 1, totalPairs: 4, previewToken: null }
        : { items: [{ ...example, errors: [] }], validCount: 1, errorCount: 0, totalPairs: 4, previewToken: 'fixture-check' } })
    }
    if (path.endsWith('/bulk/apply')) {
      applyCalls++
      applied = true
      applyBody = request.postData() ?? ''
      return route.fulfill({ json: { createdCount: 1, totalPairs: 4, ids: [19] } })
    }
    if (path === '/api/planning/workload') return route.fulfill({ json: applied ? [{
      id: 19, version: 1, assignedCount: 0, input: {
        subjectId: 2, kind: 'лекция', participants: [{ groupId: 3, subgroup: 0 }], teacherIds: [4], equipmentIds: [],
        from: '2027-02-01', to: '2027-02-28', lessonCount: 4, durationMinutes: 90, maxPerWeek: null, weekLabels: [],
      },
    }] : [] })
    if (path === '/api/catalog/subjects') return route.fulfill({ json: [{ id: 2, name: 'ООП' }] })
    if (path === '/api/catalog/groups') return route.fulfill({ json: [{ id: 3, name: 'ВИС31' }] })
    if (path === '/api/catalog/teachers') return route.fulfill({ json: [{ id: 4, name: 'Пример преподавателя', subjectIds: [2] }] })
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await page.getByText('Учебная нагрузка', { exact: true }).click()
  await page.getByText('Загрузить нагрузку из Excel или JSON', { exact: true }).click()
  await expect(page.getByRole('link', { name: 'Скачать шаблон Excel' })).toHaveAttribute('href', '/workload-template.xlsx')
  await page.getByLabel('Файл нагрузки').setInputFiles({
    name: 'test-workload.json', mimeType: 'application/json', buffer: Buffer.from('{}'),
  })
  await page.getByLabel('Начало общего периода').fill('2027-02-01')
  await page.getByLabel('Конец общего периода').fill('2027-02-28')
  return { counts: () => ({ applyCalls, previewCalls, applyBody }) }
}

test('валидный файл: период проверяется один раз, сохранение и переход в расчёт выполняются отдельно', async ({ page }) => {
  const { counts } = await showImporter(page)
  const check = page.getByRole('button', { name: 'Проверить файл нагрузки' })
  await check.click()
  await expect(page.getByText('Готово строк: 1')).toBeVisible()
  await expect(page.getByText('Пар к загрузке: 4')).toBeVisible()
  expect(counts().applyCalls).toBe(0)
  await page.getByLabel('Конец общего периода').fill('2027-03-01')
  const save = page.getByRole('button', { name: 'Сохранить проверенную нагрузку' })
  await expect(save).toHaveCount(0)
  await check.click()
  await save.click()
  expect(counts()).toMatchObject({ previewCalls: 2, applyCalls: 1 })
  expect(counts().applyBody).toContain('name="previewToken"')
  expect(counts().applyBody).toContain('fixture-check')
  expect(counts().applyBody).toContain('2027-03-01')
  await expect(page.getByText('Сохранено записей: 1 · пар: 4.', { exact: false })).toBeVisible()
  await expect(page.getByText('Записей нагрузки: 1', { exact: true })).toBeVisible()
  const calculation = page.locator('#workload-calculation')
  await expect(calculation).not.toHaveAttribute('open', '')
  await page.getByRole('button', { name: 'Перейти к расчёту по нагрузке' }).click()
  await expect(calculation).toHaveAttribute('open', '')
  await expect(calculation.locator('summary')).toBeFocused()
  await expect(calculation.getByText('ООП', { exact: false }).first()).toBeVisible()
})

test('строка с проблемой указывает точное место, запрещая сохранение всего файла', async ({ page }) => {
  await page.setViewportSize({ width: 393, height: 800 })
  const { counts } = await showImporter(page, true)
  await page.getByRole('button', { name: 'Проверить файл нагрузки' }).click()
  await expect(page.getByText('С ошибками: 1')).toBeVisible()
  const issues = page.getByRole('table')
  await expect(issues.getByRole('rowheader', { name: '6' })).toBeVisible()
  await expect(issues.getByText('Преподаватель не найден в справочнике.')).toBeVisible()
  await expect(issues.getByRole('rowheader', { name: '2' })).toHaveCount(0)
  await page.getByRole('checkbox', { name: 'Показывать только строки с ошибками' }).uncheck()
  await expect(issues.getByRole('rowheader', { name: '2' })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Сохранить проверенную нагрузку' })).toBeDisabled()
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(393)
  expect(counts().applyCalls).toBe(0)
})

for (const colorScheme of ['light', 'dark'] as const) {
  test(`импорт нагрузки читается в теме ${colorScheme}, включая ошибки и статус`, async ({ page }) => {
    await page.emulateMedia({ colorScheme, reducedMotion: 'reduce' })
    await page.setViewportSize({ width: colorScheme === 'dark' ? 393 : 1366, height: 900 })
    await showImporter(page, true)
    await expect(page.locator('html')).toHaveAttribute('data-sf-theme', colorScheme)
    const panel = page.locator('.bulk-workload')
    await expect(panel).toBeVisible()
    await page.getByRole('button', { name: 'Проверить файл нагрузки' }).click()
    await expect(panel.locator('.bulk-workload__invalid')).toBeVisible()
    await expect(panel.locator('.bulk-workload__stats span').first()).toBeVisible()
    const ratios = await panel.evaluate(element => {
      function luminance(color: string) {
        const [r, g, b] = Array.from(color.matchAll(/[\d.]+/g), match => Number(match[0]) / 255)
          .map(c => c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4)
        return 0.2126 * r + 0.7152 * g + 0.0722 * b
      }
      return [
        ['summary strong', '.bulk-workload'],
        ['summary small', '.bulk-workload'],
        ['.bulk-workload__body a', '.bulk-workload'],
        ['.bulk-workload__period label', '.bulk-workload'],
        ['thead th', 'thead'],
        ['.bulk-workload__invalid td', '.bulk-workload__invalid'],
        ['.bulk-workload__stats span', '.bulk-workload__stats span'],
      ].map(([text, surface]) => {
        const fg = luminance(getComputedStyle(element.querySelector(text)!).color)
        const bg = luminance(getComputedStyle(element.closest(surface) ?? element.querySelector(surface)!).backgroundColor)
        return { text, contrast: (Math.max(fg, bg) + 0.05) / (Math.min(fg, bg) + 0.05) }
      })
    })
    for (const { text, contrast } of ratios) expect(contrast, text).toBeGreaterThanOrEqual(4.5)
  })
}
