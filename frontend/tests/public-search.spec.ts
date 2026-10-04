import { expect, test } from '@playwright/test'

test('Публичный поиск и выбор нескольких групп, преподавателей и аудиторий', async ({ page, request }) => {
  test.skip(process.env.RUN_PUBLICATION_TEST !== '1', 'Проверяется после загрузки опубликованного снимка')
  await page.goto('/')
  await expect(page.getByText('Найдено занятий:', { exact: false })).toBeVisible()
  for (const [kind, label] of [['groups', 'Группа'], ['teachers', 'Преподаватель'], ['rooms', 'Аудитория']] as const) {
    const names: string[] = await (await request.get(`/api/public/resources?kind=${kind}`)).json()
    await page.getByLabel('Смотреть по', { exact: true }).selectOption(kind)
    await page.getByLabel(label, { exact: true }).fill(names[0])
    await page.getByRole('button', { name: `Выбрать ${names[0]}`, exact: true }).click()
    const params = new URLSearchParams({ kind, resource: names[0] })
    const expected = await (await request.get(`/api/public/search?${params}`)).json()
    await expect(page.getByText(`Найдено занятий: ${expected.total} ·`, { exact: false })).toBeVisible()
    if (names.length > 1) {
      await page.getByLabel(label, { exact: true }).fill(names[1])
      await page.getByRole('button', { name: `Выбрать ${names[1]}`, exact: true }).click()
      params.append('resource', names[1])
      const combined = await (await request.get(`/api/public/search?${params}`)).json()
      await expect(page.getByText(`Найдено занятий: ${combined.total} ·`, { exact: false })).toBeVisible()
    }
    await page.getByRole('button', { name: 'Показать все', exact: true }).click()
    await page.getByLabel('Поиск в расписании', { exact: true }).fill(names[0].toLocaleLowerCase('ru'))
    const found = await (await request.get(`/api/public/search?${new URLSearchParams({ kind, q: names[0] })}`)).json()
    await expect(page.getByText(`Найдено занятий: ${found.total} ·`, { exact: false })).toBeVisible()
    await page.getByLabel('Поиск в расписании', { exact: true }).fill('несуществующее занятие 99999')
    await expect(page.getByText('Найдено занятий: 0 ·', { exact: false })).toBeVisible()
    await page.getByLabel('Поиск в расписании', { exact: true }).fill('')
  }
})
