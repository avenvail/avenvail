import { expect, test } from './base'
import { signIn } from './helpers'

test('phones pick a settings page from a menu', async ({ page }) => {
	await signIn(page)
	await page.setViewportSize({ width: 390, height: 844 })
	await page.goto('/settings/tags')
	const menu = page.getByTestId('settings-page-menu')
	await expect(menu).toHaveText('Tags')
	await menu.click()
	await expect(page.getByRole('menu').getByText('Library')).toBeVisible()
	await page.getByRole('menuitem', { name: 'Storage' }).click()
	await expect(page).toHaveURL(/\/settings\/storage$/)
	await expect(menu).toHaveText('Storage')
})
