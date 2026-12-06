import { readFile } from 'node:fs/promises'
import { expect, test } from './base'
import { confirmIdentity, signIn } from './helpers'

test('ShareX setup issues a token, config and working test upload', async ({ page, request }) => {
	await signIn(page)
	await confirmIdentity(page)
	await page.getByRole('navigation', { name: 'Secondary' }).getByRole('link', { name: 'Settings' }).click()
	await page.getByRole('navigation', { name: 'Settings' }).first().getByRole('link', { name: 'Upload clients' }).click()
	await expect(page).toHaveURL(/\/settings\/clients$/)

	await page.getByLabel('Name').fill(`e2e-${Date.now().toString(36)}`)
	await page.getByLabel('Links expire').click()
	await page.getByRole('option', { name: 'After 7 days' }).click()
	await page.getByRole('button', { name: 'Create token and config' }).click()

	const token = await page.locator('input[readonly]').first().inputValue()
	expect(token).toMatch(/^avn_/)

	const download = page.waitForEvent('download')
	await page.getByRole('button', { name: 'Download ShareX config' }).click()
	const sxcu = JSON.parse(await readFile(await (await download).path(), 'utf8'))
	expect(sxcu.Headers.Authorization).toBe(`Bearer ${token}`)
	expect(sxcu.DeletionURL).toBe('{json:deletionUrl}')
	expect(sxcu.ErrorMessage).toBe('{json:detail}')

	await page.getByRole('button', { name: 'Send test upload' }).click()
	const link = page.getByRole('link', { name: /\/s\// })
	await expect(link).toBeVisible()
	const raw = await request.get(`${await link.getAttribute('href')}/raw`)
	expect(raw.headers()['content-type']).toContain('image/png')

	const deletion = await page.getByRole('link', { name: /\/d\// }).getAttribute('href')
	expect((await request.get(deletion!)).status()).toBe(200)

	await page.getByRole('button', { name: 'Delete test file' }).click()
	await expect(page.getByText('Deleted', { exact: true })).toBeVisible()
	expect((await request.get(`${await link.getAttribute('href')}/raw`)).status()).toBe(404)
})

test('upload clients get configs and scripts with the token filled in', async ({ page }) => {
	await signIn(page)
	await confirmIdentity(page)
	await page.goto('/settings/sharex')
	await expect(page).toHaveURL(/\/settings\/clients$/)

	await page.getByTestId('client-select').click()
	await page.getByRole('option', { name: 'iShare (macOS)' }).click()
	await expect(page.getByLabel('Name')).toHaveValue('iShare (macOS)')
	await expect(page.getByRole('heading', { name: 'Connect iShare (macOS)' })).toBeVisible()
	await page.getByLabel('Name').fill(`e2e-${Date.now().toString(36)}`)
	await page.getByRole('button', { name: 'Create token and config' }).click()
	const token = await page.locator('input[readonly]').first().inputValue()

	let download = page.waitForEvent('download')
	await page.getByRole('button', { name: 'Download iShare config' }).click()
	const iscu = JSON.parse(await readFile(await (await download).path(), 'utf8'))
	expect(iscu.headers.Authorization).toBe(`Bearer ${token}`)
	expect(iscu.responseURL).toBe('{{url}}')

	await page.getByTestId('client-select').click()
	await page.getByRole('option', { name: 'Flameshot (Linux)' }).click()
	download = page.waitForEvent('download')
	await page.getByRole('button', { name: 'Download Flameshot script' }).click()
	const saved = await download
	expect(saved.suggestedFilename()).toBe('avenvail-flameshot.sh')
	const script = await readFile(await saved.path(), 'utf8')
	expect(script).toContain(`AVENVAIL_TOKEN='${token}'`)
	expect(script).toContain('flameshot gui --raw')

	await page.getByTestId('client-select').click()
	await page.getByRole('option', { name: 'curl' }).click()
	await expect(page.getByText(`Authorization: Bearer ${token}`)).toBeVisible()
})
