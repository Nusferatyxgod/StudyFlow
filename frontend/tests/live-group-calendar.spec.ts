import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test.skip(process.env.RUN_GROUP_CALENDAR_TEST !== '1', 'Добавляет и переносит занятия только на отдельном тестовом стенде')
test.use({ trace: 'off', screenshot: 'off', video: 'off' })

test('Перенос обновляет кабинет и подписку студента, отмена и восстановление сохраняют UID', async ({ browser, page, request, baseURL }) => {
  test.setTimeout(180_000)
  const origin = new URL(baseURL!)
  expect(['127.0.0.1', 'localhost']).toContain(origin.hostname)
  expect(origin.port).not.toMatch(/^(8080|18080|)$/)
  const password = process.env.DISPATCHER_PASSWORD!
  const auth = await request.post('/api/auth/login', { data: { login: 'dispatcher', password } })
  expect(auth.status()).toBe(200)
  const headers = { Authorization: 'Bearer ' + (await auth.json()).token }
  const tag = 'Тест-' + randomUUID().slice(0, 8)
  const date = (offset: number) => new Date(Date.now() + 3 * 3600000 + offset * 86400000).toISOString().slice(0, 10)
  const before = date(1), after = date(2)

  async function create(kind: string, fields = {}) {
    const response = await request.post('/api/catalog/' + kind, { headers, data: { name: tag + '-' + kind, ...fields } })
    expect(response.status()).toBe(201)
    return response.json()
  }
  const group = await create('groups', { studentCount: 30 })
  const subject = await create('subjects')
  const teacher = await create('teachers', { subjectIds: [subject.id] })
  const room = await create('rooms', { capacity: 35, equipmentIds: [], equipmentKnown: true })
  async function change(action: object) {
    const { revision } = await (await request.get('/api/public/version')).json()
    const result = await request.post('/api/planning/published-changes/confirm', { headers, data: { revision, ...action } })
    expect(result.status(), (await result.text()).slice(0, 300)).toBe(200)
  }
  await change({ operation: 'add', lesson: { groupId: group.id, subjectId: subject.id, teacherId: teacher.id,
    roomId: room.id, date: before, startsAt: '08:30', endsAt: '10:05', equipmentIds: [] } })
  const path = '/api/public/schedule?group=' + encodeURIComponent(group.name)
  const [original] = await (await request.get(path)).json()

  const student = await browser.newPage({ viewport: { width: 390, height: 844 } })
  try {
    const login = 'calendar-' + randomUUID().slice(0, 8) + '@campus.example'
    const studentPassword = 'Study-' + randomUUID()
    expect((await request.post('/api/auth/register', { data: { login, password: studentPassword, displayName: 'Тестовый Студент' } })).status()).toBe(201)
    await student.goto('/student')
    await student.getByLabel('Логин', { exact: true }).fill(login)
    await student.getByLabel('Пароль', { exact: true }).fill(studentPassword)
    await student.getByRole('button', { name: 'Войти', exact: true }).click()
    await student.getByRole('searchbox', { name: 'Моя группа' }).fill(group.name)
    await student.getByRole('button', { name: group.name, exact: true }).click()
    await expect(student.locator('.student-next')).toContainText(subject.name)
    await student.getByText('Подписаться на расписание').click()
    const url = await student.getByLabel('Ссылка на календарь группы').inputValue()
    expect(new URL(url).origin).toBe(origin.origin)
    const feed = async () => {
      const result = await request.get(url)
      expect(result.status()).toBe(200)
      expect(result.headers()['content-type']).toContain('text/calendar')
      return (await result.text()).replaceAll('\r\n ', '')
    }
    const first = await feed()
    const uid = first.split('\r\n').find(line => line.startsWith('UID:'))
    expect(uid).toBeTruthy()
    expect(first).toContain('DTSTART:' + before.replaceAll('-', '') + 'T053000Z')
    expect(first).not.toContain(teacher.name)

    await page.goto('/planner')
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(password)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByText('Перенести опубликованную пару', { exact: true }).click()
    await chooseCatalogOption(page, 'Группа опубликованной пары', group.name)
    await page.getByLabel('Текущая дата пары').fill(before)
    await page.getByRole('button', { name: 'Найти пары', exact: true }).click()
    await page.getByRole('button', { name: 'Перенести пару', exact: true }).click()
    await page.getByLabel('Новая дата').fill(after)
    await page.getByRole('button', { name: 'Посмотреть изменение', exact: true }).click()
    const publish = page.getByRole('button', { name: 'Опубликовать перенос одной пары' })
    await expect(publish).toBeVisible()
    expect(await feed()).toBe(first)
    await publish.click()
    await expect(page.getByText('Пара перенесена. Остальное расписание не менялось.')).toBeVisible({ timeout: 60_000 })
    await student.getByRole('button', { name: 'Обновить расписание' }).click()
    const previous = 'Перенос · было ' + before.split('-').reverse().join('.') + ' 08:30–10:05'
    await expect(student.locator('.student-next')).toContainText(previous)
    await expect(student.locator('.lessons')).toContainText(previous)
    const moved = await feed()
    expect(moved.split('\r\n').filter(line => line.startsWith('UID:'))).toEqual([uid])
    expect(moved).toContain('DTSTART:' + after.replaceAll('-', '') + 'T053000Z')
    await change({ operation: 'remove', lessonId: original.id })
    expect(await feed()).not.toContain('BEGIN:VEVENT')
    await change({ operation: 'restore', lessonId: original.id })
    expect((await feed()).split('\r\n').filter(line => line.startsWith('UID:'))).toEqual([uid])
  } finally { await student.close() }
})
