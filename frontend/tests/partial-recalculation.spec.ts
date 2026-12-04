import { randomUUID } from 'node:crypto'
import { expect, test, type APIResponse } from '@playwright/test'

test.skip(process.env.RUN_PARTIAL_RECALC_TEST !== '1', 'Requires an isolated Planning database.')
test.use({ trace: 'off', screenshot: 'off' })

test('частичный пересчёт сохраняет остальные пары и отклоняет изменения после предпросмотра', async ({ request, baseURL }) => {
  expect(new URL(baseURL!).hostname).toMatch(/^(?:127\.0\.0\.1|localhost)$/)
  const salt = randomUUID().slice(0, 10)
  const day = '2099-12-01'
  const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  expect(login.status()).toBe(200)
  const headers = { Authorization: 'Bearer ' + (await login.json()).token }
  const planning = '/api/planning'
  async function json(response: APIResponse, expected = 200) {
    expect(response.status(), (await response.text()).slice(0, 500)).toBe(expected)
    return response.json()
  }
  async function make(kind: string, extra = {}) {
    return json(await request.post('/api/catalog/' + kind, { headers, data: { name: kind + '-' + salt, ...extra } }), 201)
  }
  const subject = await make('subjects')
  const teacher = await make('teachers', { subjectIds: [subject.id] })
  const group = await make('groups', { studentCount: 22 })
  const equipment = await make('equipment')
  await make('rooms', { capacity: 30, equipmentIds: [equipment.id] })
  const otherEquip = await json(await request.post('/api/catalog/equipment', { headers, data: { name: 'missing-equipment-' + salt } }), 201)
  const weekday = ((new Date(day + 'T00:00:00Z').getUTCDay() + 6) % 7) + 1
  const windows = [
    { startsAt: '09:00', endsAt: '10:30' },
    { startsAt: '11:00', endsAt: '12:30' },
    { startsAt: '13:00', endsAt: '14:30' },
  ]
  const calendarInput = { name: 'partial-' + salt, from: day, to: day, slots: windows.map(x => ({ ...x, weekday })), excludedDates: [] }
  const calendar = await json(await request.post(planning + '/calendars', { headers, data: { input: calendarInput, version: 0 } }))
  async function workload(kind: string, equipmentIds = [equipment.id]) {
    const input = { kind, subjectId: subject.id, teacherIds: [teacher.id], participants: [{ groupId: group.id, subgroup: 0 }],
      from: day, to: day, lessonCount: 1, durationMinutes: 90, equipmentIds }
    return json(await request.post(planning + '/workload', { headers, data: { input, version: 0 } }))
  }
  const selected = await workload('Лекция')
  const fixed = await workload('Практика')
  const impossible = await workload('Лабораторная', [otherEquip.id])
  const standard = planning + '/workload-calculation'
  const checkEquipment = await json(await request.post(standard + '/preview', { headers, data: { calendarId: calendar.id, workloadIds: [impossible.id] } }))
  expect(checkEquipment.placed).toHaveLength(0)
  expect(checkEquipment.unplaced[0].reason).toContain('Аудиторий с подтверждённым комплектом: 0')
  expect(checkEquipment.unplaced[0].reason).toContain(otherEquip.name)

  const preview = await json(await request.post(standard + '/preview', { headers, data: { calendarId: calendar.id, workloadIds: [selected.id, fixed.id] } }))
  expect(preview.placed).toHaveLength(2)
  const saved = await json(await request.post(standard + '/' + preview.calculationId + '/apply', { headers }))
  async function draft() {
    return (await json(await request.get(planning + '/generated-drafts', { headers }))).find((row: { id: string }) => row.id === saved.id)
  }
  const previous = await draft()
  const old = previous.lessons.find((row: { workloadId: number }) => row.workloadId === selected.id)
  const locked = previous.lessons.find((row: { workloadId: number }) => row.workloadId === fixed.id)
  const base = planning + '/generated-drafts/' + saved.id + '/partial-recalculation'
  const previewPartial = () => request.post(base + '/preview', { headers, data: { expectedVersion: previous.version, workloadIds: [selected.id] } })
  const apply = (id: string) => request.post(base + '/' + id + '/apply', { headers, data: { expectedVersion: previous.version } })
  const publication = await json(await request.get('/api/public/version'))
  const blocked = await json(await request.post(planning + '/unavailability', { headers, data: { version: 0,
    input: { kind: 'groups', resourceId: group.id, date: day, startsAt: old.startsAt, endsAt: old.endsAt, reason: 'Исходный интервал занят' },
  } }))
  const proposed = await json(await previewPartial())
  expect(proposed.canApply).toBe(true)
  expect(proposed.changes).toHaveLength(1)
  expect(proposed.changes[0].before).toEqual(old)
  expect(proposed.changes[0].after.startsAt).not.toBe(locked.startsAt)
  expect(await draft()).toEqual(previous)
  expect((await request.post(standard + '/' + proposed.id + '/apply', { headers })).status()).toBe(404)

  // New Catalog data invalidates a preview, but does not touch the draft.
  await json(await request.post('/api/catalog/equipment', { headers, data: { name: 'new-' + salt } }), 201)
  expect((await apply(proposed.id)).status()).toBe(409)
  expect(await draft()).toEqual(previous)
  const fresh = await json(await previewPartial())
  expect(fresh.canApply).toBe(true)
  const destination = fresh.changes[0].after
  const destinationBlock = await json(await request.post(planning + '/unavailability', { headers, data: { version: 0,
    input: { kind: 'groups', resourceId: group.id, date: day, startsAt: destination.startsAt, endsAt: destination.endsAt, reason: 'Новый интервал занят' },
  } }))
  expect((await apply(fresh.id)).status()).toBe(409)
  const incomplete = await json(await previewPartial())
  expect(incomplete.canApply).toBe(false)
  expect(incomplete.id).toBeNull()
  expect(incomplete.failed[0].reason).toContain('недоступность')
  expect(incomplete.failed[0].reason).toContain('занятость')
  expect(await draft()).toEqual(previous)
  expect((await request.delete(planning + '/unavailability/' + destinationBlock.id + '?version=' + destinationBlock.version, { headers })).status()).toBe(204)
  const complete = await json(await previewPartial())
  expect(complete.canApply).toBe(true)
  const changed = await json(await apply(complete.id))
  expect(changed.version).toBe(previous.version + 1)
  expect(changed.lessons.find((row: { workloadId: number }) => row.workloadId === fixed.id)).toEqual(locked)
  expect(changed.lessons.find((row: { workloadId: number }) => row.workloadId === selected.id)).toEqual(complete.changes[0].after)
  expect(changed.removedLessons).toEqual(previous.removedLessons)
  expect((await apply(complete.id)).status()).toBe(409)
  expect(await json(await request.get('/api/public/version'))).toEqual(publication)
  expect((await request.delete(planning + '/unavailability/' + blocked.id + '?version=' + blocked.version, { headers })).status()).toBe(204)
})
