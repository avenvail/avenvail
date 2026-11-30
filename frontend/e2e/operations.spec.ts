import { expect, test } from '@playwright/test'

test('an admin sees scheduled jobs and can run storage cleanup now', async ({ page }) => {
  await page.goto('/settings/operations')
  await expect(page.getByRole('heading', { name: 'Operations' })).toBeVisible()
  await expect(page.getByTestId('job-counts')).toContainText('Failed')
  const cleanup = page.getByTestId('recurring-jobs').locator('li', { hasText: 'Storage cleanup' })
  await expect(cleanup.getByText('Every 15 minutes')).toBeVisible()
  await cleanup.getByRole('button', { name: 'Run now' }).click()
  await expect(page.getByText('Storage cleanup will run shortly', { exact: true })).toBeVisible()
  await expect(cleanup.getByText(/Last run/)).toBeVisible({ timeout: 15_000 })
  await expect(page.getByText('Storage cleanup finished', { exact: true })).toBeVisible({ timeout: 15_000 })
  await expect(page.getByText('No failed jobs')).toBeVisible()
})
