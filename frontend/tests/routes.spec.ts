import { expect, test } from '@playwright/test'

test('Расписание и составитель открываются по отдельным адресам и в отдельных вкладках', async ({ context, page }) => {
  await page.goto('/schedule')
  const navigation = page.getByRole('navigation', { name: 'Основная навигация' })
  const schedule = navigation.getByRole('link', { name: 'Расписание', exact: true })
  const planner = navigation.getByRole('link', { name: 'Составитель', exact: true })
  const catalog = navigation.getByRole('link', { name: 'Справочники и вход', exact: true })
  await expect(schedule).toHaveAttribute('href', '/schedule')
  await expect(planner).toHaveAttribute('href', '/planner')
  await expect(catalog).toHaveAttribute('href', '/catalog')
  await expect(schedule).toHaveAttribute('aria-current', 'page')
  await expect(page.getByRole('heading', { name: /Расписание занятий/ })).toBeVisible()

  const secondTab = await context.newPage()
  await secondTab.goto('/planner')
  await expect(secondTab.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
  const publicOpening = context.waitForEvent('page')
  await expect(secondTab.getByRole('link', { name: /Открыть готовое расписание в новой вкладке/ })).toHaveCount(0)
  await secondTab.getByRole('navigation', { name: 'Основная навигация' })
    .getByRole('link', { name: 'Расписание', exact: true }).click({ modifiers: ['ControlOrMeta'] })
  const publicTab = await publicOpening
  await expect(publicTab).toHaveURL(/\/schedule$/)
  await expect(publicTab.getByRole('heading', { name: /Расписание занятий/ })).toBeVisible()
  await expect(secondTab).toHaveURL(/\/planner$/)
  await publicTab.close()
  await secondTab.reload()
  await expect(secondTab.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
  await expect(page).toHaveURL(/\/schedule$/)
  await expect(page.getByRole('heading', { name: /Расписание занятий/ })).toBeVisible()

  await planner.click()
  await expect(page).toHaveURL(/\/planner$/)
  await expect(planner).toHaveAttribute('aria-current', 'page')
  await page.goBack()
  await expect(page).toHaveURL(/\/schedule$/)
  await expect(schedule).toHaveAttribute('aria-current', 'page')
  await page.goForward()
  await expect(page).toHaveURL(/\/planner$/)
  await expect(page.getByRole('heading', { name: 'Вход', exact: true })).toBeVisible()
})

test('Студент видит замену без номера недели и сохраняет свою группу', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 })
  // Sunday UTC is already Monday in Moscow.
  await page.clock.setFixedTime(new Date('2026-11-29T21:30:00Z'))
  await page.route('**/api/public/notice', route => route.fulfill({ json: { notice: null } }))
  await page.route('**/api/public/resources?*', route => route.fulfill({ json: ['ТЕСТ-31'] }))
  const base = { group: 'ТЕСТ-31', day: '2026-11-30', startsAt: '09:00', endsAt: '10:30', teacher: 'Преподаватель', room: 'А-201', kind: 'Лекция' }
  await page.route('**/api/public/search?*', route => route.fulfill({ json: { total: 3, lessons: [
    { ...base, id: 1, subject: 'Математика' },
    { ...base, id: 2, subject: 'Физика', startsAt: '10:45', endsAt: '12:15', isReplacement: true },
    { ...base, id: 3, subject: 'Информатика', startsAt: '12:30', endsAt: '14:00', replacementStatus: 'cancelled' },
  ] } }))
  await page.goto('/schedule')
  const cards = page.locator('.lessons > li')
  await expect(cards.filter({ hasText: 'Математика' })).toContainText('А-201')
  await expect(cards.filter({ hasText: 'Физика' }).getByText('Замена', { exact: true })).toBeVisible()
  await expect(cards.filter({ hasText: 'Информатика' })).toContainText('Занятие отменено')
  await page.getByRole('searchbox', { name: 'Группа', exact: true }).fill('ТЕСТ')
  await page.getByRole('button', { name: 'Выбрать ТЕСТ-31' }).click()
  await expect(page.getByRole('button', { name: 'Убрать ТЕСТ-31' })).toBeVisible()
  await page.reload()
  await expect(page.getByRole('button', { name: 'Убрать ТЕСТ-31' })).toBeVisible()
  const byDate = (from: string, to: string) => page.waitForRequest(request => {
    const url = new URL(request.url())
    return url.pathname === '/api/public/search' && url.searchParams.get('from') === from &&
      url.searchParams.get('to') === to && url.searchParams.get('resource') === 'ТЕСТ-31'
  })
  const today = byDate('2026-11-30', '2026-11-30')
  await page.getByRole('button', { name: 'Сегодня', exact: true }).click()
  await today
  const week = byDate('2026-11-30', '2026-12-06')
  await page.getByRole('button', { name: 'Неделя', exact: true }).click()
  await week
  await expect(page.getByRole('button', { name: 'Неделя', exact: true })).toHaveAttribute('aria-pressed', 'true')
  await expect(cards).toHaveCount(3)
  await page.getByRole('button', { name: 'Неделя', exact: true }).click()
  await expect(cards).toHaveCount(3)
  const datePicker = page.getByRole('button', { name: 'Открыть календарь расписания' })
  await datePicker.click()
  const month = page.getByRole('group', { name: 'Выбор даты расписания' })
  await expect(month).toBeVisible()
  await page.getByRole('button', { name: 'Следующий месяц' }).click()
  await expect(month.getByText(/декабрь 2026/i)).toBeVisible()
  const day = byDate('2026-12-03', '2026-12-03')
  await month.getByRole('button', { name: /\b3 декабря 2026/ }).click()
  await day
  await expect(datePicker).toBeFocused()
  await expect(month).toHaveCount(0)
  const strip = page.getByRole('group', { name: 'Дни выбранной недели' })
  await expect(strip.getByRole('button', { name: /\b3 декабря 2026/ })).toHaveAttribute('aria-pressed', 'true')
  await page.screenshot({ path: '../output/playwright/student-experiment.png', fullPage: true })
})
