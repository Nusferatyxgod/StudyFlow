import { defineConfig } from '@playwright/test'
export default defineConfig({
  testDir: './tests',
  use: { baseURL: process.env.STUDYFLOW_URL ?? 'http://localhost:8080', browserName: 'chromium', screenshot: 'only-on-failure', trace: 'retain-on-failure' },
  workers: 1,
  reporter: 'list',
})
