import { expect, test } from '@playwright/test'

test('an admin imports a folder, then imports it again without duplicates', async ({ page }) => {
  const folder = `E2E import ${Date.now()}`
  await page.goto('/settings/imports')
  await expect(page.getByRole('heading', { name: 'Imports', exact: true })).toBeVisible()
  await page.getByTestId('new-import').click()

  await page.getByTestId('import-source').getByText('Folder on the server').click()
  await page.getByRole('button', { name: 'Next' }).click()
  await page.getByTestId('import-folder').fill(folder)
  await expect(page.getByText('Upload workflows don\'t run for imported files.')).toBeVisible()
  await page.getByTestId('import-scan').click()

  await expect(page.getByTestId('import-state')).toHaveText('Ready to start', { timeout: 15_000 })
  const groups = page.getByTestId('import-groups')
  await expect(groups.getByRole('button', { name: /Files to import\s*3/ })).toBeVisible()
  await expect(groups.getByRole('button', { name: /Folders to create\s*2/ })).toBeVisible()
  await groups.getByRole('button', { name: /Files to import/ }).click()
  await expect(page.getByTestId('import-items')).toContainText('notes/drafts/first.txt')

  await page.getByTestId('import-start').click()
  await expect(page.getByTestId('import-state')).toHaveText('Completed', { timeout: 30_000 })
  await expect(groups.getByRole('button', { name: /Files imported\s*3/ })).toBeVisible()

  await page.getByRole('button', { name: 'Import new files' }).click()
  await expect(page.getByTestId('import-state')).toHaveText('Ready to start', { timeout: 15_000 })
  await expect(groups.getByRole('button', { name: /Already imported\s*3/ })).toBeVisible()
  await expect(groups.getByRole('button', { name: /Files to import\s*0/ })).toBeVisible()
  await page.getByRole('button', { name: 'Cancel import' }).click()
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel import' }).click()
  await expect(page.getByTestId('import-state')).toHaveText('Canceled')

  await page.goto('/')
  await expect(page.getByTestId('folder-tree').getByText(folder)).toBeVisible()
})
