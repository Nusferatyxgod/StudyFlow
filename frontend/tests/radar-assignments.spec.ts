import { randomUUID } from 'node:crypto'
import { crc32 } from 'node:zlib'
import { expect, test } from '@playwright/test'

// Minimal valid Word Open XML package, stored rather than deflated so the transfer
// exercises a file above 20 MiB without committing a binary fixture.
function largeWordDocument(): Buffer {
  const members: [string, Buffer][] = [
    ['[Content_Types].xml', Buffer.from('<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')],
    ['_rels/.rels', Buffer.from('<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>')],
    ['word/document.xml', Buffer.concat([
      Buffer.from('<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Проверка загрузки</w:t></w:r></w:p></w:body></w:document>'),
      Buffer.alloc(22 * 1024 * 1024, 0x20),
    ])],
  ]
  const contents: Buffer[] = [], directory: Buffer[] = []
  let offset = 0, directoryBytes = 0
  for (const [name, data] of members) {
    const fileName = Buffer.from(name), crc = crc32(data)
    const local = Buffer.alloc(30), central = Buffer.alloc(46)
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4)
    local.writeUInt32LE(crc, 14); local.writeUInt32LE(data.length, 18); local.writeUInt32LE(data.length, 22)
    local.writeUInt16LE(fileName.length, 26)
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6)
    central.writeUInt32LE(crc, 16); central.writeUInt32LE(data.length, 20); central.writeUInt32LE(data.length, 24)
    central.writeUInt16LE(fileName.length, 28); central.writeUInt32LE(offset, 42)
    contents.push(local, fileName, data); directory.push(central, fileName)
    offset += local.length + fileName.length + data.length
    directoryBytes += central.length + fileName.length
  }
  const end = Buffer.alloc(22); end.writeUInt32LE(0x06054b50, 0)
  end.writeUInt16LE(members.length, 8); end.writeUInt16LE(members.length, 10)
  end.writeUInt32LE(directoryBytes, 12); end.writeUInt32LE(offset, 16)
  return Buffer.concat([...contents, ...directory, end])
}

const teacherLogin = process.env.RADAR_TEACHER_LOGIN ?? 'prep-demo'
const teacherPassword = process.env.RADAR_TEACHER_PASSWORD
test.skip(!teacherPassword, 'Запускается только на стенде с тестовой учёткой преподавателя')

test('ДЗ преподавателя попадает в Radar и отметка видна только своему студенту', async ({ browser, page, request }) => {
  test.setTimeout(90000)
  page.setDefaultTimeout(12000)
  const title = 'ДЗ по ООП ' + randomUUID().slice(0, 8)
  const fileTitle = 'ДЗ файлом ' + randomUUID().slice(0, 8)
  let fileId: number | undefined
  const studentLogin = 'radar-ci-' + randomUUID().slice(0, 8) + '@example.net'
  const studentPassword = 'radar-ci-password-' + randomUUID()
  const group = 'ВИС31'
  const route = '/api/radar/group-assignments'
  const auth = async (login: string, password: string) => {
    const response = await request.post('/api/auth/login', { data: { login, password } })
    expect(response.status()).toBe(200)
    return { Authorization: 'Bearer ' + (await response.json()).token }
  }
  expect((await request.post('/api/auth/register', { data: { login: studentLogin, password: studentPassword, displayName: 'Тестов Студент' } })).status()).toBe(201)
  const headers = await auth(studentLogin, studentPassword)
  const other = await auth('student', process.env.STUDENT_PASSWORD!)
  const teacher = await auth(teacherLogin, teacherPassword!)
  await page.goto('/student')
  await page.getByLabel('Логин', { exact: true }).fill(teacherLogin)
  await page.getByLabel('Пароль', { exact: true }).fill(teacherPassword!)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByLabel('Название', { exact: true }).fill(title)
  await page.getByLabel('Что нужно сделать').fill('Объяснить virtual на примере.')
  await page.getByRole('button', { name: 'Проверить нагрузку', exact: true }).click()
  await expect(page.getByText('с новым ДЗ', { exact: false })).toBeVisible()
  const publish = page.waitForResponse(response => response.url().endsWith('/api/radar/teacher/assignments') &&
    response.request().method() === 'POST')
  await page.getByRole('button', { name: 'Опубликовать ДЗ', exact: true }).click()
  const created = await publish
  expect(created.status()).toBe(201)
  const { id, dueDate } = await created.json()
  try {
    expect((await request.put('/api/auth/student-preferences', { headers, data: { group: 'ДРУГАЯ' } })).status()).toBe(200)
    expect((await request.put(route + '/' + id + '/progress', { headers, data: { completed: true } })).status()).toBe(404)
    expect((await request.put('/api/auth/student-preferences', { headers, data: { group } })).status()).toBe(200)
    expect((await request.put('/api/auth/student-preferences', { headers: other, data: { group } })).status()).toBe(200)
    expect((await request.delete('/api/radar/teacher/assignments/' + id, { headers })).status()).toBe(403)

    const file = { name: 'reshenie.docx', mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', buffer: largeWordDocument() }
    expect(file.buffer.length).toBeGreaterThan(20 * 1024 * 1024)
    const inPersonUpload = await request.post(route + '/' + id + '/submission', { headers, multipart: { file } })
    expect(inPersonUpload.status()).toBe(409)
    await page.getByLabel('Название', { exact: true }).fill(fileTitle)
    await page.getByRole('combobox', { name: 'Как сдавать', exact: true }).selectOption('file')
    await page.getByRole('button', { name: 'Проверить нагрузку', exact: true }).click()
    await expect(page.getByText('с новым ДЗ', { exact: false })).toBeVisible()
    const filePublish = page.waitForResponse(response => response.url().endsWith('/api/radar/teacher/assignments') &&
      response.request().method() === 'POST')
    await page.getByRole('button', { name: 'Опубликовать ДЗ', exact: true }).click()
    const response = await filePublish
    expect(response.status()).toBe(201)
    const publishedFileAssignment = await response.json()
    expect(publishedFileAssignment.submissionMode).toBe('file')
    fileId = publishedFileAssignment.id
    const submissionRoute = route + '/' + fileId + '/submission'

    const ctx = await browser.newContext({ viewport: { width: 393, height: 860 } })
    try {
      const pupil = await ctx.newPage()
      pupil.setDefaultTimeout(20000)
      await pupil.goto('/student')
      await pupil.getByLabel('Логин', { exact: true }).fill(studentLogin)
      await pupil.getByLabel('Пароль', { exact: true }).fill(studentPassword)
      await pupil.getByRole('button', { name: 'Войти', exact: true }).click()
      const radar = pupil.getByRole('region', { name: 'Deadline Radar', exact: true })
      const assignment = radar.locator('li').filter({ hasText: title })
      await expect(assignment).toBeVisible()
      await expect(assignment.locator('time')).toHaveAttribute('datetime', dueDate)
      await expect(assignment.getByRole('button', { name: /Изменить|Удалить/ })).toHaveCount(0)
      await assignment.getByRole('button', { name: /Отметить выполненным/ }).click()
      await expect(assignment).toHaveCount(0)
      await pupil.reload()
      await radar.getByRole('button', { name: 'Выполнено', exact: true }).click()
      await expect(assignment).toBeVisible()
      const otherResponse = await request.get(route, { headers: other })
      expect(otherResponse.ok()).toBeTruthy()
      expect((await otherResponse.json()).find((row: { id: number }) => row.id === id)).toMatchObject({ title, dueDate, completed: false })
      await assignment.getByRole('button', { name: /Снять отметку/ }).click()
      await expect(assignment).toHaveCount(0)
      await radar.getByRole('button', { name: '7 дней', exact: true }).click()
      await expect(assignment).toBeVisible()
      const fileAssignment = radar.locator('li').filter({ hasText: fileTitle })
      await expect(fileAssignment).toBeVisible()
      await fileAssignment.locator('input[type=file]').setInputFiles(file)
      const fileUpload = pupil.waitForResponse(r => r.url().endsWith(submissionRoute) && r.request().method() === 'POST')
      await fileAssignment.getByRole('button', { name: /^(Сдать|Отправить) файл$/ }).click()
      expect((await fileUpload).status()).toBe(200)
      await expect(radar.getByText('Файл сдан преподавателю.', { exact: true })).toBeVisible()
      await expect(radar.getByRole('button', { name: '7 дней', exact: true })).toHaveAttribute('aria-pressed', 'true')
      await expect(assignment).toBeVisible()
      await expect(fileAssignment).toHaveCount(0)
      await radar.getByRole('button', { name: 'Выполнено', exact: true }).click()
      await expect(fileAssignment.getByText(file.name, { exact: false })).toBeVisible()
      await pupil.reload()
      const teacherList = '/api/radar/teacher/assignments/' + fileId + '/submissions'
      const list = await request.get(teacherList, { headers: teacher })
      expect(list.status()).toBe(200)
      const uploads = await list.json()
      expect(uploads).toHaveLength(1)
      expect(uploads[0]).toMatchObject({ fileName: file.name, sizeBytes: file.buffer.length })
      expect((await request.get(teacherList, { headers })).status()).toBe(403)
      expect((await request.get(submissionRoute, { headers: other })).status()).toBe(404)
      const download = await request.get(teacherList + '/' + uploads[0].id + '/file', { headers: teacher })
      expect(download.ok()).toBeTruthy()
      expect(download.headers()['content-disposition']).toContain('attachment')
      expect(download.headers()['x-content-type-options']).toBe('nosniff')
      expect((await download.body()).equals(file.buffer), "Word document must match byte for byte").toBe(true)
      const submittedCard = page.locator('.radar-list > li').filter({ hasText: fileTitle })
      await submittedCard.getByText('Сданные работы', { exact: false }).click()
      await expect(submittedCard.getByText(file.name, { exact: false })).toBeVisible()
      const saved = page.waitForEvent('download')
      await submittedCard.getByRole('button', { name: /Скачать/ }).click()
      expect((await saved).suggestedFilename()).toBe(file.name)

      // Rejected uploads must never overwrite the existing submission.
      const empty = { ...file, buffer: Buffer.alloc(0) }
      expect((await request.post(submissionRoute, { headers, multipart: { file: empty } })).status()).toBe(400)
      const maxBytes = 50 * 1024 * 1024
      const overflow = { ...file, buffer: Buffer.alloc(maxBytes + 1, 0x62) }
      expect((await request.post(submissionRoute, { headers, multipart: { file: overflow } })).status()).toBe(413)
      expect((await (await request.get(submissionRoute, { headers })).body()).equals(file.buffer)).toBe(true)

      // Exactly 50 MiB is allowed. A second upload replaces the first, not adding another row.
      const replacement = { ...file, name: 'reshenie-v2.txt', buffer: Buffer.alloc(maxBytes, 0x61) }
      expect((await request.post(submissionRoute, { headers, multipart: { file: replacement } })).status()).toBe(200)
      const afterReplacement = await request.get(teacherList, { headers: teacher })
      expect(afterReplacement.ok()).toBeTruthy()
      const current = await afterReplacement.json()
      expect(current).toHaveLength(1)
      expect(current[0]).toMatchObject({ fileName: replacement.name, sizeBytes: maxBytes })
      expect((await (await request.get(submissionRoute, { headers })).body()).equals(replacement.buffer)).toBe(true)

      // Changing groups removes access without changing the saved submission.
      expect((await request.put('/api/auth/student-preferences', { headers, data: { group: 'ДРУГАЯ' } })).status()).toBe(200)
      expect((await request.get(submissionRoute, { headers })).status()).toBe(404)
      expect((await request.put('/api/auth/student-preferences', { headers, data: { group } })).status()).toBe(200)
      expect((await request.get(submissionRoute, { headers })).status()).toBe(200)

    } finally { await ctx.close() }
  } finally {
    if (fileId) expect((await request.delete('/api/radar/teacher/assignments/' + fileId, { headers: teacher })).status()).toBe(204)
    expect((await request.delete('/api/radar/teacher/assignments/' + id, { headers: teacher })).status()).toBe(204)
    await request.put('/api/auth/student-preferences', { headers: other, data: { group: null } })
  }
})
