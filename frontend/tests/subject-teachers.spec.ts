import { expect, test } from '@playwright/test'
import { chooseCatalogOption } from './catalog-picker-helper'

test('Преподаватели закрепляются через дисциплину; замена и удаление сохраняют предмет', async ({ page, request }) => {
  test.setTimeout(60_000)
  const auth = await request.post('/api/auth/login', { data: { login: 'dispatcher', password: process.env.DISPATCHER_PASSWORD } })
  expect(auth.ok()).toBeTruthy()
  const { token } = await auth.json()
  const headers = { Authorization: `Bearer ${token}` }
  const teacherIds: number[] = []
  let subjectId: number | undefined
  const run = Date.now()
  const subjectName = `Браузерная дисциплина закрепления ${run}`
  const teacherNames = [`Браузерный преподаватель Иванов ${run}`, `Браузерный преподаватель Петров ${run}`]
  try {
    for (const name of teacherNames) {
      const response = await request.post('/api/catalog/teachers', { headers, data: { name } })
      expect(response.status()).toBe(201)
      teacherIds.push((await response.json()).id)
    }
    await page.goto('/')
    await page.getByRole('link', { name: 'Войти' }).click()
    await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await page.getByRole('heading', { name: 'Аудитория 201', exact: true }).waitFor()
    await page.getByRole('button', { name: 'Дисциплины', exact: true }).click()
    await page.getByLabel('Название', { exact: true }).fill(subjectName)
    await page.getByLabel('Поиск преподавателя', { exact: true }).fill(teacherNames[0])
    await page.getByRole('checkbox', { name: teacherNames[0], exact: true }).check()
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click()
    const row = page.getByRole('listitem').filter({ has: page.getByRole('heading', { name: subjectName, exact: true }) })
    await expect(row).toContainText(`Закреплённые преподаватели: ${teacherNames[0]}`)
    const subjects = await (await request.get('/api/catalog/subjects', { headers })).json()
    subjectId = subjects.find((subject: { name: string }) => subject.name === subjectName).id
    expect(subjects.find((subject: { id: number }) => subject.id === subjectId).teacherIds).toEqual([teacherIds[0]])

    // Выбор переживает поиск другого преподавателя, а изменение доступно с клавиатуры.
    await row.getByRole('button', { name: `Изменить ${subjectName}`, exact: true }).click()
    await page.getByLabel('Поиск преподавателя', { exact: true }).fill(teacherNames[0])
    await page.getByRole('checkbox', { name: teacherNames[0], exact: true }).uncheck()
    await page.getByLabel('Поиск преподавателя', { exact: true }).fill(teacherNames[1])
    const replacement = page.getByRole('checkbox', { name: teacherNames[1], exact: true })
    await replacement.focus()
    await page.keyboard.press('Space')
    await expect(replacement).toBeChecked()
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click()
    await expect(row).toContainText(`Закреплённые преподаватели: ${teacherNames[1]}`)
    await expect(row).not.toContainText(teacherNames[0])

    await page.getByRole('link', { name: 'Составитель', exact: true }).click()
    await page.getByText('Создание занятий вручную', { exact: true }).click()
    await chooseCatalogOption(page, 'Дисциплина занятия', subjectName)
    const teacherPicker = page.getByRole('combobox', { name: 'Преподаватель занятия' })
    await teacherPicker.fill(teacherNames[0])
    await expect(page.getByText('Ничего не найдено.', { exact: true })).toBeVisible()
    await chooseCatalogOption(page, 'Преподаватель занятия', teacherNames[1])
    await chooseCatalogOption(page, 'Дисциплина занятия', 'Базы данных')
    await expect(teacherPicker).toHaveValue('')
    await teacherPicker.fill(teacherNames[1])
    await expect(page.getByText('Ничего не найдено.', { exact: true })).toBeVisible()
    await page.getByRole('link', { name: 'Справочники', exact: true }).click()

    await page.getByRole('button', { name: 'Преподаватели', exact: true }).click()
    await page.getByLabel('Поиск в справочнике').fill(teacherNames[1])
    await page.getByRole('button', { name: `Изменить ${teacherNames[1]}`, exact: true }).click()
    await expect(page.getByRole('checkbox')).toHaveCount(0)
    await page.getByLabel('ФИО преподавателя', { exact: true }).fill(`${teacherNames[1]} новое`)
    await page.getByRole('button', { name: 'Сохранить', exact: true }).click()
    const renamedRow = page.getByRole('listitem').filter({ has: page.getByRole('heading', { name: `${teacherNames[1]} новое`, exact: true }) })
    await expect(renamedRow).toContainText(subjectName)
    await renamedRow.getByRole('button', { name: `Удалить ${teacherNames[1]} новое`, exact: true }).click()
    await expect(page.getByText('Дисциплины сохранятся', { exact: false })).toBeVisible()
    await page.getByRole('button', { name: 'Подтвердить удаление', exact: true }).click()
    await expect(renamedRow).toHaveCount(0)
    teacherIds.pop()
    await page.getByRole('button', { name: 'Дисциплины', exact: true }).click()
    await page.getByLabel('Поиск в справочнике').fill(subjectName)
    await expect(row).toContainText('Закреплённые преподаватели: Не назначены')

    await page.getByRole('button', { name: 'Выйти', exact: true }).click()
    await page.getByLabel('Логин', { exact: true }).fill('student')
    await page.getByLabel('Пароль', { exact: true }).fill(process.env.STUDENT_PASSWORD!)
    await page.getByRole('button', { name: 'Войти', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Кабинет студента', exact: true })).toBeVisible()
    await expect(page.getByRole('button', { name: 'Дисциплины', exact: true })).toHaveCount(0)
    await expect(row).toHaveCount(0)
    await page.goto('/catalog')
    await expect(page).toHaveURL(/\/student$/)
    await expect(page.getByLabel('Поиск преподавателя', { exact: true })).toHaveCount(0)
    await page.getByRole('button', { name: 'Выйти', exact: true }).click()
  } finally {
    for (const id of teacherIds) {
      expect((await request.delete(`/api/catalog/teachers/${id}`, { headers })).status()).toBe(204)
    }
    if (subjectId !== undefined) {
      expect((await request.delete(`/api/catalog/subjects/${subjectId}`, { headers })).status()).toBe(204)
    }
    await request.post('/api/auth/logout', { headers })
  }
})

