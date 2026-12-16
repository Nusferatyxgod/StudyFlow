import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'

test('Составитель предпочитает тип, допускает подходящий резерв и не снимает требование к оборудованию', async ({ page, request, baseURL }) => {
  test.skip(process.env.RUN_ROOM_PRIORITY_TEST !== '1', 'Только изолированный стенд')
  const url = new URL(baseURL!)
  expect(['127.0.0.1', 'localhost']).toContain(url.hostname)
  expect(url.port).not.toBe('18080')
  const password = process.env.DISPATCHER_PASSWORD!
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password } })
  expect(login.status()).toBe(200)
  const { token } = await login.json()
  const headers = { Authorization: 'Bearer ' + token }
  const tag = 'Тип кабинета ' + randomUUID().slice(0, 8)
  async function create(path: string, data: object) {
    const response = await request.post('/api/' + path, { headers, data })
    expect(response.ok(), await response.text()).toBe(true)
    return (await response.json()).id as number
  }
  const eqChem = await create('catalog/equipment', { name: tag + ' химия' })
  const eqAgro = await create('catalog/equipment', { name: tag + ' агро' })
  const eqNoRoom = await create('catalog/equipment', { name: tag + ' обязательный отсутствует' })
  const room = (capacity: number, roomType: string, equipmentIds: number[], suffix: string) =>
    create('catalog/rooms', { name: tag + ' ' + suffix, capacity, roomType, equipmentKnown: true, equipmentIds })
  // Nonpreferred room sorts before the preferred one; do not mistake alphabetical order for the preference.
  await room(35, 'Универсальная', [eqChem], '00 универсальная')
  await room(15, 'Лаборатория', [eqChem], '01 слишком малая')
  await room(35, 'Лаборатория', [], '02 без оборудования')
  const preferred = await room(35, 'Лаборатория', [eqChem], '99 лаборатория')
  const reserve = await room(35, 'Универсальная', [eqAgro], '00 подходящая резервная')
  const groupId = await create('catalog/groups', { name: tag, studentCount: 30 })
  const date = '2098-01-06'
  const nativeDay = new Date(date + 'T12:00:00Z').getUTCDay()
  const calendarId = await create('planning/calendars', { version: 0, input: { name: tag, from: date, to: date, excludedDates: [],
    slots: [{ weekday: nativeDay || 7, startsAt: '08:30', endsAt: '10:05' }] } })
  async function work(equipmentId: number) {
    const subject = tag + ' ' + equipmentId
    const subjectId = await create('catalog/subjects', { name: subject })
    const teacherId = await create('catalog/teachers', { name: subject, subjectIds: [subjectId] })
    return create('planning/workload', { version: 0, input: {
      kind: 'Лабораторная', subjectId, from: date, to: date, teacherIds: [teacherId], participants: [{ groupId, subgroup: 0 }],
      equipmentIds: [equipmentId], durationMinutes: 95, lessonCount: 1,
    } })
  }
  const primaryId = await work(eqChem)
  const reserveId = await work(eqAgro)
  const noRoomId = await work(eqNoRoom)

  await page.goto('/planner')
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(password)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByText('Расчёт по нагрузке', { exact: true }).click()
  await page.getByLabel('Календарь расчёта').selectOption(String(calendarId))
  await page.getByLabel('Поиск нагрузки для расчёта').fill(tag)
  // Chromium may discard a consumed streamed response before response.text().
  // Read the real server reply once and forward those same bytes to the page.
  const streams: string[] = []
  await page.route('**/api/planning/workload-calculation/preview-stream', async route => {
    const reply = await route.fetch()
    streams.push(await reply.text())
    await route.fulfill({ response: reply })
  })
  let previous: number | undefined
  async function preview(id: number) {
    if (previous != null) await page.getByRole('checkbox', { name: new RegExp('№' + previous + ' ·') }).uncheck()
    await page.getByRole('checkbox', { name: new RegExp('№' + id + ' ·') }).check()
    previous = id
    const response = page.waitForResponse(r => r.url().endsWith('/api/planning/workload-calculation/preview-stream') && r.request().method() === 'POST')
    await page.getByRole('button', { name: 'Рассчитать предварительно', exact: true }).click()
    const result = await response
    expect(result.status()).toBe(200)
    const events = streams.shift()
    expect(events).toBeTruthy()
    const last = events!.trim().split('\n').map(line => JSON.parse(line)).at(-1)
    expect(last?.type, JSON.stringify(last)).toBe('result')
    return last.data
  }
  const first = await preview(primaryId)
  expect(first.placed).toHaveLength(1)
  expect(first.placed[0].roomId).toBe(preferred)
  expect(first.placed[0].roomTypeMismatch).toBeFalsy()
  await expect(page.locator('.result-lesson')).toContainText('99 лаборатория')

  const second = await preview(reserveId)
  expect(second.placed).toHaveLength(1)
  expect(second.placed[0].roomId).toBe(reserve)
  expect(second.placed[0].roomTypeMismatch).toBeTruthy()
  await expect(page.locator('.result-lesson')).toContainText('Тип аудитории отличается от предпочтительного')

  const third = await preview(noRoomId)
  expect(third.placed).toHaveLength(0)
  expect(third.unplaced).toHaveLength(1)
})
