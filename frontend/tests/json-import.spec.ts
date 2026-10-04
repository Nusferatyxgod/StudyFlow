import { expect, test } from '@playwright/test'

test('JSON папка: предпросмотр, исходные поля и отдельный черновик', async ({ page }) => {
  await page.goto('/')
  await page.getByRole('button', { name: 'Справочники и вход' }).click()
  await page.getByLabel('Логин', { exact: true }).fill('dispatcher')
  await page.getByLabel('Пароль', { exact: true }).fill(process.env.DISPATCHER_PASSWORD!)
  await page.getByRole('button', { name: 'Войти', exact: true }).click()
  await page.getByRole('button', { name: 'Планирование', exact: true }).click()
  await page.getByLabel('Папка снимка JSON 0.1', { exact: true }).setInputFiles(process.env.JSON_IMPORT_FOLDER ?? '/tmp/studyflow-import-test.zip.json-browser-folder')
  await page.getByRole('button', { name: 'Предварительный просмотр JSON', exact: true }).click()
  await expect(page.getByText('Исходных строк: 3;', { exact: false })).toBeVisible()
  await page.getByText('Сведения источника занятия №1', { exact: true }).click()
  await expect(page.getByText('"id": "lesson:one"', { exact: false })).toBeVisible()
  await page.getByLabel('Название импортированного черновика').fill('JSON браузерный черновик')
  await page.getByRole('button', { name: 'Подтвердить импорт в отдельный черновик', exact: true }).click()
  await expect(page.getByText('Создан отдельный черновик. Расписание не опубликовано.', { exact: true })).toBeVisible()
  await expect(page.getByText('Найдено занятий: 3', { exact: true })).toBeVisible()
})
