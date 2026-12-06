import { expect, test } from './base'

test('a short link made in Sharing redirects and counts the click', async ({ page }) => {
	const code = `e2e-${Date.now()}`
	await page.goto('/short-links')
	await page.getByTestId('short-link-new').click()
	const dialog = page.getByRole('dialog', { name: 'New short link' })
	await dialog.getByTestId('short-link-url').fill('example.com/e2e')
	await dialog.getByTestId('short-link-code').fill(code)
	await dialog.getByTestId('short-link-create').click()

	await expect(page.getByTestId('short-link-created')).toBeVisible()
	await page.getByRole('button', { name: 'Done' }).click()
	const row = page.getByTestId('short-links').getByRole('row').filter({ hasText: code })
	await expect(row).toContainText('https://example.com/e2e')

	const response = await page.request.get(`/l/${code.toUpperCase()}`, { maxRedirects: 0 })
	expect(response.status()).toBe(302)
	expect(response.headers().location).toBe('https://example.com/e2e')
	await page.reload()
	await expect(row.getByRole('cell').nth(2)).toHaveText('1')
})
