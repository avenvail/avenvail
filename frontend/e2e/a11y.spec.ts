import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type TestInfo } from './base'
import { openSection, signIn } from './helpers'

test.describe.configure({ mode: 'parallel' })

const png = Buffer.from(
	'iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAYAAABytg0kAAAAEUlEQVR4nGMwTpv5H4QZYAwAScgIxZY+l5IAAAAASUVORK5CYII=',
	'base64',
)

async function audit(page: Page, label: string, info: TestInfo) {
	await page.waitForLoadState('networkidle')
	const { violations } = await new AxeBuilder({ page })
		.withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
		.analyze()
	const summary = violations.map(v => `${v.id} (${v.impact}): ${v.nodes.map(n => n.target.join(' ')).join(', ')}`)
	if (summary.length > 0) {
		await info.attach(label, { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' })
	}
	expect(summary, `${label} has accessibility violations`).toEqual([])
}

async function fitsWidth(page: Page, label: string, info: TestInfo) {
	const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
	if (overflow > 0) {
		await info.attach(label, { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' })
	}
	expect(overflow, `${label} scrolls horizontally at ${page.viewportSize()?.width}px`).toBeLessThanOrEqual(0)
}

async function seed(page: Page) {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const name = `e2e-${run}-a11y.png`
	await signIn(page)
	await page.getByTestId('file-input').setInputFiles({ name, mimeType: 'image/png', buffer: png })
	await page.getByTestId('file-list').getByRole('button', { name: name }).click()
	const detail = page.getByTestId('file-detail')
	await openSection(detail, 'shares')
	await detail.getByRole('button', { name: 'Create share link' }).click()
	await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
	await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
	const shareUrl = new URL((await detail.getByTestId('share-list').locator('code').first().textContent())!.trim())
	const fileUrl = page.url()

	const code = `e2e-${run}-a11y.py`
	await page.getByTestId('file-input').setInputFiles({ name: code, mimeType: 'text/plain', buffer: Buffer.from('# Highlighted\ndef f(x=None):\n    return "s" + str(42)\n') })
	await page.getByTestId('file-list').getByRole('button', { name: code }).click()
	await expect(detail.getByTestId('file-name')).toHaveText(code)
	await openSection(detail, 'shares')
	await detail.getByRole('button', { name: 'Create share link' }).click()
	await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
	await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
	const textShareUrl = new URL((await detail.getByTestId('share-list').locator('code').first().textContent())!.trim())
	await page.goto(fileUrl)

	const folder = `e2e-${run}-a11y-folder`
	await page.getByTestId('bulk-clear').click()
	await page.getByRole('button', { name: 'New folder' }).first().click()
	await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(folder)
	await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
	await page.getByTestId('folder-list').getByRole('link', { name: folder }).click()
	await page.getByRole('button', { name: 'New folder' }).first().click()
	await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(`${folder}-child`)
	await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
	await page.getByTestId('folder-list').getByRole('link', { name: `${folder}-child` }).click()
	const folderUrl = page.url()
	await page.goto(fileUrl)

	const trashed = `e2e-${run}-a11y-trashed.txt`
	await page.getByTestId('file-input').setInputFiles({ name: trashed, mimeType: 'text/plain', buffer: Buffer.from('trash\n') })
	await page.getByTestId('file-list').getByRole('button', { name: trashed }).click()
	await detail.getByRole('button', { name: 'File actions' }).click()
	await page.getByRole('menuitem', { name: 'Delete' }).click()
	await page.getByRole('dialog', { name: 'Move to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
	await expect(detail).toBeHidden()

	const routes = [fileUrl, folderUrl, '/shares', '/upload-requests', '/trash', '/share-target', '/settings/clients', '/settings/tokens', '/settings/storage', '/settings/users', '/settings/operations', '/settings/imports', '/settings/imports/new', '/settings/watched-folders', '/settings/security', '/settings/authentication', '/settings/tags', '/settings/fields', '/automations', '/automations/templates', '/automations/templates/extract-receipt-details', '/automations/connections', '/automations/quarantine', '/short-links', shareUrl.pathname, textShareUrl.pathname, '/s/does-not-exist']
	return { run, name, fileUrl, routes }
}

for (const scheme of ['light', 'dark'] as const) {
	test(`pages pass axe in ${scheme}`, async ({ page, browser }, info) => {
		test.setTimeout(120_000)
		const { run, name, fileUrl, routes } = await seed(page)
		const detail = page.getByTestId('file-detail')
		await page.emulateMedia({ colorScheme: scheme })
		for (const route of routes) {
			await page.goto(route)
			await audit(page, `${route} (${scheme})`, info)
		}

		await page.goto(fileUrl)
		await openSection(detail, 'shares')
		await detail.getByRole('button', { name: 'New link' }).click()
		await expect(page.getByRole('dialog', { name: 'Create share link' })).toBeVisible()
		await audit(page, `share dialog (${scheme})`, info)
		await page.keyboard.press('Escape')

		await detail.getByRole('button', { name: 'Open full-screen preview' }).click()
		await expect(page.getByRole('dialog', { name })).toBeVisible()
		await audit(page, `image preview (${scheme})`, info)
		await page.keyboard.press('Escape')
		await expect(page.getByRole('dialog', { name })).toBeHidden()

		await detail.getByRole('button', { name: 'File actions' }).click()

		await page.getByRole('menuitem', { name: 'Move' }).click()
		await expect(page.getByRole('dialog', { name: 'Move to' })).toBeVisible()
		await audit(page, `move dialog (${scheme})`, info)
		await page.keyboard.press('Escape')

		await page.keyboard.press('ControlOrMeta+k')
		await page.getByRole('dialog', { name: 'Search' }).getByRole('textbox').fill(run)
		await expect(page.getByRole('dialog', { name: 'Search' }).getByRole('group', { name: 'Files', exact: true }).getByRole('option').filter({ hasText: name })).toBeVisible()
		await audit(page, `search palette (${scheme})`, info)
		await page.keyboard.press('Escape')

		const guest = await browser.newContext({ storageState: { cookies: [], origins: [] }, colorScheme: scheme })
		const login = await guest.newPage()
		await login.goto('/login')
		await expect(login.getByRole('button', { name: 'Sign in' })).toBeVisible()
		await audit(login, `/login (${scheme})`, info)
		await guest.close()
	})
}

test('pages fit a 390px screen', async ({ page, browser }, info) => {
	test.setTimeout(120_000)
	const { routes } = await seed(page)
	const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, storageState: await page.context().storageState() })
	const small = await phone.newPage()
	for (const route of ['/', ...routes]) {
		await small.goto(route)
		await small.waitForLoadState('networkidle')
		await fitsWidth(small, `${route} (390px)`, info)
	}
	await phone.close()
})
