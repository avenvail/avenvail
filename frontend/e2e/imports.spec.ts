import { fileURLToPath } from 'node:url'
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

test('an admin imports a Zipline user and keeps old links working', async ({ page }) => {
	const folder = `E2E Zipline ${Date.now()}`
	await page.goto('/settings/imports/new')
	await page.getByTestId('import-source').getByText('Zipline', { exact: true }).click()
	await page.getByRole('button', { name: 'Next' }).click()

	await page.getByTestId('zipline-form').locator('input[type="file"]').setInputFiles(fileURLToPath(new URL('./fixtures/zipline-export.json', import.meta.url)))
	await expect(page.getByText('Zipline 4.8.4 · 1 user')).toBeVisible()
	await page.getByRole('combobox', { name: 'Import root' }).click()
	await page.getByRole('option', { name: /zipline$/ }).click()
	await page.getByTestId('storage-path').fill('uploads')
	await expect(page.getByTestId('zipline-form').getByText('old.example', { exact: true })).toBeVisible()
	await page.getByTestId('import-folder').fill(folder)
	await page.getByTestId('import-scan').click()

	await expect(page.getByTestId('import-state')).toHaveText('Ready to start', { timeout: 15_000 })
	const links = page.getByTestId('import-links')
	await expect(links).toContainText('old.example')
	await expect(links.getByText('Shares to create').locator('..')).toContainText('1')
	await expect(page.getByTestId('import-groups').getByRole('button', { name: /Files imported privately\s*1/ })).toBeVisible()

	await page.getByTestId('import-start').click()
	await expect(page.getByTestId('import-state')).toHaveText('Completed', { timeout: 30_000 })
	await expect(links.getByText('Old addresses redirecting').locator('..')).toContainText('5')

	const redirect = await page.request.get('/u/aB3dE.png', { headers: { Host: 'old.example' }, maxRedirects: 0 })
	expect(redirect.status()).toBe(302)
	expect(redirect.headers().location).toMatch(/\/s\/[^/]+\/raw$/)

	await page.getByRole('button', { name: 'Remove old links' }).click()
	await page.getByTestId('import-confirm').click()
	await expect(page.getByRole('button', { name: 'Remove old links' })).toBeHidden()
	await expect(page.getByRole('button', { name: 'Revoke imported shares' })).toBeVisible()
})

test('an admin imports an XBackBone user and keeps old links working', async ({ page }) => {
	const folder = `E2E XBackBone ${Date.now()}`
	await page.goto('/settings/imports/new')
	await page.getByTestId('import-source').getByText('XBackBone', { exact: true }).click()
	await page.getByRole('button', { name: 'Next' }).click()

	const form = page.getByTestId('xbackbone-form')
	await form.getByRole('combobox', { name: 'Import root' }).click()
	await page.getByRole('option', { name: /xbackbone$/ }).click()
	await page.getByTestId('xbackbone-database-path').fill('xbackbone.db')
	await page.getByTestId('xbackbone-read').click()
	await expect(form.getByText('3 users')).toBeVisible()
	await expect(page.getByTestId('xbackbone-user')).toContainText('admin · 6 uploads')

	await form.getByRole('combobox', { name: 'Import root' }).last().click()
	await page.getByRole('option', { name: /xbackbone$/ }).click()
	await page.getByTestId('storage-path').fill('storage')
	await form.getByPlaceholder('Add a hostname').fill('old.example')
	await form.getByPlaceholder('Add a hostname').press('Enter')
	await page.getByTestId('import-folder').fill(folder)
	await page.getByTestId('import-scan').click()

	await expect(page.getByTestId('import-state')).toHaveText('Ready to start', { timeout: 15_000 })
	const groups = page.getByTestId('import-groups')
	await expect(groups.getByRole('button', { name: /Files imported privately\s*1/ })).toBeVisible()
	await expect(page.getByTestId('import-links')).toContainText('old.example')

	await page.getByTestId('import-start').click()
	await expect(page.getByTestId('import-state')).toHaveText('Completed', { timeout: 30_000 })

	const page302 = await page.request.get('/DISa7/holiday-sunset', { headers: { Host: 'old.example' }, maxRedirects: 0 })
	expect(page302.status()).toBe(302)
	expect(page302.headers().location).toMatch(/\/s\/[^/]+$/)
	const raw = await page.request.get('/DISa7/holiday-sunset/raw.png', { headers: { Host: 'old.example' }, maxRedirects: 0 })
	expect(raw.headers().location).toMatch(/\/s\/[^/]+\/raw$/)
	const hidden = await page.request.get('/DISa7/BidEgejA89', { headers: { Host: 'old.example' }, maxRedirects: 0 })
	expect(hidden.status()).toBe(404)
})
