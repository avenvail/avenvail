import { readFile } from 'node:fs/promises'
import { expect, test } from './base'
import { confirmIdentity, signIn } from './helpers'

test('ShareX setup issues a token, config and working test upload', async ({ page, request }) => {
	await signIn(page)
	await confirmIdentity(page)
	await page.getByRole('navigation', { name: 'Secondary' }).getByRole('link', { name: 'Settings' }).click()
	await page.getByRole('navigation', { name: 'Settings' }).first().getByRole('link', { name: 'ShareX' }).click()
	await expect(page).toHaveURL(/\/settings\/sharex$/)

	await page.getByLabel('Name').fill(`e2e-${Date.now().toString(36)}`)
	await page.getByRole('combobox').first().click()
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
