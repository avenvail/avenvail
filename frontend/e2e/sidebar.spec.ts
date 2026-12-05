import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from './base'
import { signIn } from './helpers'

const mainLinks = ['Files', 'Duplicates', 'Trash', 'Shared links', 'Upload requests', 'Workflows', 'Connections', 'Quarantine']
const secondaryLinks = ['Settings', 'Documentation']

async function expectAccessibleNav(page: Page) {
	const { violations } = await new AxeBuilder({ page }).include('[data-testid="nav-main"]').include('[data-testid="nav-bottom"]').withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
	expect(violations.map(v => v.id)).toEqual([])
}

function quarantined(page: Page, count: number) {
	return page.route(url => url.pathname === '/api/v1/quarantine', route => route.fulfill({ json: Array.from({ length: count }, () => ({})) }))
}

test('collapsed sidebar keeps an accessible name on every link', async ({ page }) => {
	await quarantined(page, 2)
	await signIn(page)
	await page.getByRole('button', { name: 'Collapse sidebar' }).click()
	const main = page.getByRole('navigation', { name: 'Main' })
	await expect(main.getByText('Library', { exact: true })).toBeHidden()
	for (const name of mainLinks) await expect(main.getByRole('link', { name })).toHaveCount(1)
	await expect(main.getByRole('link', { name: 'Quarantine, 2 waiting' })).toBeVisible()
	await expectAccessibleNav(page)
	const secondary = page.getByRole('navigation', { name: 'Secondary' })
	for (const name of secondaryLinks) await expect(secondary.getByRole('link', { name })).toHaveCount(1)

	await main.getByRole('link', { name: 'Connections' }).click()
	await expect(page).toHaveURL(/\/automations\/connections$/)
	await expect(main.locator('[aria-current="page"]')).toHaveAccessibleName('Connections')
	await page.getByRole('button', { name: 'Expand sidebar' }).click()
	await expect(main.getByText('Automation', { exact: true })).toBeVisible()
})

test('expanded sidebar shows the quarantine count', async ({ page }) => {
	await quarantined(page, 3)
	await signIn(page)
	await expect(page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Quarantine 3', exact: true })).toBeVisible()
	await expectAccessibleNav(page)
})

test('mobile sidebar has the same sections and closes after choosing a page', async ({ page }) => {
	await page.setViewportSize({ width: 390, height: 844 })
	await signIn(page)
	await page.getByRole('button', { name: 'Open sidebar' }).click()
	const main = page.getByRole('navigation', { name: 'Main' })
	for (const heading of ['Library', 'Sharing', 'Automation']) await expect(main.getByText(heading, { exact: true })).toBeVisible()
	await main.getByRole('link', { name: 'Upload requests' }).click()
	await expect(page).toHaveURL(/\/upload-requests$/)
	await expect(main).toBeHidden()
	await expect(page.getByRole('button', { name: 'Open sidebar' })).toBeVisible()
})
