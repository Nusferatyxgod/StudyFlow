import { expect, test } from '@playwright/test'
import type { Page } from '@playwright/test'

test.use({ launchOptions: { executablePath: process.env.STUDYFLOW_CHROME_EXECUTABLE } })

const draftId = '11111111-1111-4111-8111-111111111111'
const planId = '22222222-2222-4222-8222-222222222222'
const calendar = { id: 1, version: 1, input: { name: 'Пробный календарь', from: '2027-02-01', to: '2027-02-28', excludedDates: [], weeks: [], slots: [{ weekday: 1, startsAt: '09:00', endsAt: '16:00' }] } }
const fixtureData = {
  subjects: [{ id: 5, name: 'Математика' }, { id: 6, name: 'Физика' }, { id: 7, name: 'Информатика' }],
  groups: [{ id: 3, name: 'ВИС31', studentCount: 24 }, { id: 4, name: 'ВИС32', studentCount: 20 }],
  teachers: [{ id: 8, name: 'Петрова', subjectIds: [5, 6, 7] }],
  rooms: [{ id: 9, name: 'А-201', capacity: 30, equipmentIds: [] }, { id: 10, name: 'Б-305', capacity: 30, equipmentIds: [] }],
  equipment: [],
}
const lesson = { workloadId: 17, number: 1, subjectId: 5, kind: 'Лекция', participants: [{ groupId: 3, subgroup: 1 }],
  teacherId: 8, roomId: 9, date: '2027-02-01', startsAt: '09:00', endsAt: '10:30' }
const fixed = { ...lesson, workloadId: 18, subjectId: 6, kind: 'Семинар', participants: [{ groupId: 4, subgroup: 0 }], date: '2027-02-08' }
const withRemoved = { ...lesson, workloadId: 19, subjectId: 7, kind: 'Практика', startsAt: '10:45', endsAt: '12:15' }
const removed = { ...withRemoved, number: 2, date: '2027-02-08' }
const moved = { ...lesson, roomId: 10, date: '2027-02-15', startsAt: '11:00', endsAt: '12:30' }
const draft = { id: draftId, calendarId: 1, version: 7, createdAt: '2027-01-28T12:30:00Z',
  lessons: [lesson, fixed, withRemoved], removedLessons: [removed] }
const workloads = [lesson, fixed, withRemoved].map(x => ({
  id: x.workloadId, version: 1, assignedCount: 1, input: {
    subjectId: x.subjectId, kind: x.kind, participants: x.participants, teacherIds: [8], equipmentIds: [],
    from: '2027-02-01', to: '2027-02-28', durationMinutes: 90, lessonCount: 2,
  },
}))
const failure = { workloadId: 17, count: 1, reason: 'Нет аудитории с подтверждённой вместимостью и необходимым оснащением.',
  weeks: [{ weekStart: '2027-02-01', count: 1, reason: 'В этой неделе нет подходящих интервалов в календаре.' }] }

type Mode = 'complete' | 'blocked' | 'stale'
async function setup(page: Page, mode: Mode) {
  const calls = { preview: [] as unknown[], apply: [] as unknown[], publication: 0 }
  let current = draft
  await page.route('**/api/**', async route => {
    const path = new URL(route.request().url()).pathname
    if (path === '/api/auth/resume') return route.fulfill({ json: {
      token: 'fixture', user: { id: 1, role: 'dispatcher', login: 'dispatcher', displayName: 'Диспетчер' },
    } })
    if (path.startsWith('/api/catalog/')) {
      const kind = path.split('/').at(-1)! as keyof typeof fixtureData
      return route.fulfill({ json: fixtureData[kind] ?? [] })
    }
    if (path === '/api/planning/calendars') return route.fulfill({ json: [calendar] })
    if (path === '/api/planning/workload') return route.fulfill({ json: workloads })
    if (path === '/api/planning/generated-drafts') return route.fulfill({ json: [current] })
    if (path.endsWith('/workload-calculation/preview-stream')) {
      return route.fulfill({
        status: 200, contentType: 'application/x-ndjson',
        body: JSON.stringify({ type: 'result', data: {
          calculationId: 'fixture', searchMethod: 'sequential', placed: [], unplaced: [failure], alreadyScheduled: [],
          warnings: [], notice: 'Учебный результат', searchReport: null,
        } }) + '\n',
      })
    }
    if (path.endsWith('/partial-recalculation/preview')) {
      calls.preview.push(route.request().postDataJSON())
      return route.fulfill({ json: mode === 'blocked'
        ? { id: null, beforeCount: 1, afterCount: 0, changes: [], failed: [failure], warnings: ['Осталась неразмещённая пара.'], canApply: false }
        : { id: planId, beforeCount: 1, afterCount: 1, changes: [{ workloadId: 17, number: 1, before: lesson, after: moved }],
            failed: [], warnings: [], canApply: true } })
    }
    if (path.endsWith('/partial-recalculation/' + planId + '/apply')) {
      calls.apply.push(route.request().postDataJSON())
      if (mode === 'stale') return route.fulfill({ status: 409, json: { message: 'Версия черновика изменилась.' } })
      current = { ...draft, version: 8, lessons: [moved, fixed, withRemoved] }
      return route.fulfill({ json: current })
    }
    if (path.includes('/publish') || path.includes('/publication-')) calls.publication++
    return route.fulfill({ json: [] })
  })
  await page.goto('/planner')
  await expect(page.getByRole('heading', { name: 'Составитель расписания' })).toBeVisible()
  await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  return calls
}

async function openDraft(page: Page) {
  const outer = page.locator('details.card').filter({ has: page.locator('summary').filter({ hasText: /^Черновик от/ }) }).last()
  await outer.locator(':scope > summary').click()
  const section = outer.locator('details.partial-recalc')
  await section.getByText('Пересчитать часть черновика', { exact: true }).click()
  return { outer, section }
}

test('Неполный расчёт объясняет блокер по предмету, группе и неделе', async ({ page }) => {
  await setup(page, 'complete')
  await page.getByLabel('Календарь расчёта', { exact: true }).selectOption('1')
  await page.getByRole('group', { name: 'Нагрузка для расчёта', exact: true })
    .getByRole('checkbox', { name: /Математика/ }).check()
  await page.getByRole('button', { name: 'Составить расписание', exact: true }).click()
  const diagnostic = page.locator('.workload-diagnostics')
  await expect(diagnostic.getByText('Математика · Лекция · ВИС31 (подгруппа 1)', { exact: true })).toBeVisible()
  await expect(diagnostic.getByText(failure.reason, { exact: false })).toBeVisible()
  await expect(diagnostic.getByText('Справочники → Аудитории', { exact: false })).toBeVisible()
  await expect(diagnostic.getByText('интервалами и разметкой недель', { exact: false })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Сохранить результат в черновик' })).toHaveCount(0)
})

test('Пересчёт: сначала до/после, затем явное применение исключительно к черновику', async ({ page }) => {
  const calls = await setup(page, 'complete')
  const { outer, section } = await openDraft(page)
  await expect(section.getByRole('checkbox', { name: /Информатика/ })).toBeDisabled()
  await section.getByLabel('Найти нагрузку для пересчёта').fill('Математика')
  await section.getByRole('checkbox', { name: /Математика/ }).check()
  await section.getByRole('button', { name: 'Посмотреть изменения' }).click()
  await expect(section.getByText('было 1, удалось разместить 1', { exact: false })).toBeVisible()
  await expect(section.getByText('09:00–10:30 · Петрова · А-201', { exact: false })).toBeVisible()
  await expect(section.getByText('11:00–12:30 · Петрова · Б-305', { exact: false })).toBeVisible()
  expect(calls.preview).toEqual([{ expectedVersion: 7, workloadIds: [17] }])
  expect(calls.apply).toHaveLength(0)
  await section.getByRole('button', { name: 'Отменить просмотр пересчёта' }).click()
  await expect(section.getByRole('heading', { name: 'Что изменится в черновике' })).toHaveCount(0)
  await section.getByRole('button', { name: 'Посмотреть изменения' }).click()
  await section.getByRole('button', { name: 'Применить изменения к черновику' }).click()
  await expect(page.getByText('Остальные пары и публикация не изменились.', { exact: false })).toBeVisible()
  await expect(outer.getByText('2027-02-15 11:00–12:30', { exact: false })).toBeVisible()
  await expect(outer.getByText('2027-02-08 09:00–10:30', { exact: false })).toBeVisible()
  expect(calls.apply).toEqual([{ expectedVersion: 7 }])
  expect(calls.publication).toBe(0)
})

test('Неполный пересчёт и просроченный просмотр нельзя применить', async ({ page }) => {
  const blocked = await setup(page, 'blocked')
  let { section } = await openDraft(page)
  await section.getByRole('checkbox', { name: /Математика/ }).check()
  await section.getByRole('button', { name: 'Посмотреть изменения' }).click()
  await expect(section.getByText('Черновик остался прежним.', { exact: false })).toBeVisible()
  await expect(section.getByRole('button', { name: 'Применить изменения к черновику' })).toHaveCount(0)
  expect(blocked.apply).toHaveLength(0)

  await page.unroute('**/api/**')
  const stale = await setup(page, 'stale')
  ;({ section } = await openDraft(page))
  await section.getByRole('checkbox', { name: /Математика/ }).check()
  await section.getByRole('button', { name: 'Посмотреть изменения' }).click()
  await section.getByRole('button', { name: 'Применить изменения к черновику' }).click()
  await expect(section.getByRole('alert')).toContainText('Версия черновика изменилась.')
  await expect(section.getByRole('button', { name: 'Применить изменения к черновику' })).toHaveCount(0)
  expect(stale.apply).toHaveLength(1)
  expect(stale.publication).toBe(0)
})
