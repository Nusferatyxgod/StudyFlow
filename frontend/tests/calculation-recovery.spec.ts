import { expect, test } from '@playwright/test'

for (const mode of ['предварительный', 'фоновый'] as const) {
  test(`Пересчёт после конфликта сохраняет параметры — ${mode}`, async ({ page, request }) => {
    test.setTimeout(60_000)
    const login = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
    expect(login.ok()).toBeTruthy()
    const { token } = await login.json()
    const headers = { Authorization: `Bearer ${token}` }
    const tag = `Проверка пересчёта ${Date.now()}`
    const cleanup: string[] = []
    async function entry(kind: string, fields: object = {}) {
      const response = await request.post(`/api/catalog/${kind}`, { headers, data: { name: `${tag} ${kind}`, ...fields } })
      expect(response.status()).toBe(201)
      const { id } = await response.json() as { id: number }
      cleanup.push(`/api/catalog/${kind}/${id}`)
      return id
    }
    async function planning(kind: string, input: object) {
      const response = await request.post(`/api/planning/${kind}`, { headers, data: { version: 0, input } })
      expect(response.ok()).toBeTruthy()
      const { id, version } = await response.json() as { id: number; version: number }
      cleanup.push(`/api/planning/${kind}/${id}?version=${version}`)
      return id
    }
    const publicRevision = (await (await request.get('/api/public/version')).json()).revision
    const existingDrafts = await (await request.get('/api/planning/generated-drafts', { headers })).json()
    try {
      const subjectId = await entry('subjects')
      const groupId = await entry('groups', { studentCount: 20 })
      const teacherId = await entry('teachers', { subjectIds: [subjectId] })
      const equipmentId = await entry('equipment')
      const roomId = await entry('rooms', { capacity: 25, equipmentKnown: true, equipmentIds: [equipmentId] })
      const date = '2038-09-06'
      const calendar = await planning('calendars', { name: tag, from: date, to: date, slots: [
        { weekday: 1, startsAt: '09:00', endsAt: '10:30' }, { weekday: 1, startsAt: '10:45', endsAt: '12:15' }
      ], excludedDates: [] })
      const workload = await planning('workload', { subjectId, participants: [{ groupId, subgroup: 0 }], teacherIds: [teacherId],
        kind: 'Практика', from: date, to: date, lessonCount: 1, durationMinutes: 90, equipmentIds: [equipmentId] })
      await page.goto('/')
      await page.getByRole('button', { name: 'Справочники и вход' }).click()
      await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
      await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
      await page.getByRole('button', { name: 'Войти', exact: true }).click()
      await page.getByRole('button', { name: 'Планирование', exact: true }).click()
      await page.getByText('Расчёт по нагрузке', { exact: true }).click()
      await page.getByLabel('Календарь расчёта').selectOption(String(calendar))
      await page.getByRole('checkbox', { name: new RegExp(`№${workload} ·`) }).check()
      await page.getByLabel('При прочих равных предпочитать более раннее начало занятий').check()
      const preview = mode === 'предварительный'
      const route = preview ? 'workload-calculation/preview-stream' : 'calculation-jobs'
      const started = page.waitForResponse(response => response.url().endsWith(`/api/planning/${route}`) && response.request().method() === 'POST')
      if (!preview) await page.getByLabel('Предел работы решателя, секунд').fill('5')
      await page.getByRole('button', { name: preview ? 'Рассчитать предварительно' : 'Запустить в фоне' }).click()
      const start = await started
      expect(start.ok()).toBeTruthy()
      const originalJob = preview ? null : (await start.json() as { id: string }).id
      const job = (id: string) => page.locator(`[data-job-id="${id}"]`)
      if (originalJob) await job(originalJob).getByRole('button', { name: 'Открыть итог ниже' }).click()
      const result = page.locator('.calculation-result')
      await expect(result.locator('.result-time')).toHaveText('09:00–10:30')

      const manual = await request.post('/api/planning/lessons', { headers, data: { groupId, teacherId, subjectId, roomId,
        date, startsAt: '09:00', endsAt: '10:30', equipmentIds: [equipmentId] } })
      expect(manual.ok()).toBeTruthy()
      cleanup.push(`/api/planning/lessons/${(await manual.json()).id}`)
      const save = result.getByRole('button', { name: 'Сохранить результат в черновик' })
      const rejected = page.waitForResponse(response => response.url().endsWith('/apply') && response.status() === 409)
      await save.click()
      expect((await (await rejected).json()).code).toBe('calculation_stale')
      const failure = result.getByRole('region', { name: 'Ошибка сохранения расчёта' })
      await expect(failure).toBeFocused()
      await expect(failure.getByRole('alert')).toContainText('Пересечение')
      await expect(save).toHaveCount(0)
      if (preview) await failure.screenshot({ path: '../output/playwright/calculation-save-conflict.png' })
      const repeat = page.waitForResponse(response => response.request().method() === 'POST' && (preview
        ? response.url().endsWith('/preview-stream') : new URL(response.url()).pathname.endsWith(`/${originalJob}/rerun`)))
      await failure.getByRole('button', { name: 'Пересчитать с актуальными данными' }).click()
      const repeated = await repeat
      expect(repeated.ok()).toBeTruthy()
      let updatedJob: string | null = null
      if (preview) {
        expect(repeated.request().postDataJSON()).toEqual(start.request().postDataJSON())
        await expect(result.getByRole('heading', { name: 'Предварительный результат' })).toBeFocused()
      } else {
        updatedJob = (await repeated.json() as { id: string }).id
        expect(updatedJob).not.toBe(originalJob)
        const row = await request.get(`/api/planning/calculation-jobs/${updatedJob}`, { headers })
        expect((await row.json()).solverSeconds).toBe(5)
        await expect(failure.getByRole('status')).toContainText('Новая задача поставлена в очередь')
        await job(updatedJob).getByRole('button', { name: 'Открыть итог ниже' }).click()
      }
      await expect(result.locator('.result-time')).toHaveText('10:45–12:15')
      await expect(result.getByRole('region', { name: 'Сравнение с исходным расчётом' })).toBeVisible()
      await expect(failure).toHaveCount(0)
      expect(await (await request.get('/api/planning/generated-drafts', { headers })).json()).toHaveLength(existingDrafts.length)
      const saved = page.waitForResponse(response => response.url().endsWith('/apply') && response.ok())
      await save.click()
      const { id: draftId } = await (await saved).json() as { id: string }
      cleanup.push(`/api/planning/generated-drafts/${draftId}`)
      expect((await (await request.get('/api/public/version')).json()).revision).toBe(publicRevision)

      if (updatedJob) {
        await job(updatedJob).getByRole('button', { name: 'Открыть итог ниже' }).click()
        await save.click()
        await expect(failure.getByRole('alert')).toContainText('Результат уже сохранён в черновик')
        await expect(failure.getByRole('button', { name: 'Пересчитать с актуальными данными' })).toHaveCount(0)
      }
    } finally {
      for (const url of cleanup.reverse()) {
        const response = await request.delete(url, { headers })
        expect(response.ok(), url).toBeTruthy()
      }
    }
  })
}
