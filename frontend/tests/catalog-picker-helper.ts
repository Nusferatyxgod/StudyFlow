import type { Page } from '@playwright/test'

export async function chooseCatalogOption(page: Page, field: string, label: string) {
  const picker = page.getByRole('combobox', { name: field, exact: true })
  if (await picker.inputValue() === label && await picker.getAttribute('aria-expanded') === 'false') return
  await picker.fill(label)
  await page.getByRole('listbox', { name: field + ': результаты', exact: true })
    .getByRole('option').filter({ has: page.getByText(label, { exact: true }) }).click()
}
