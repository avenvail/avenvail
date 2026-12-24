import { expect, test } from '@playwright/test'

// The demo must never reach a server: every request stays on the demo's own origin.
test.beforeEach(async ({ page }) => {
	await page.route(url => !url.href.startsWith('http://127.0.0.1:4180/'), route => route.abort())
	page.on('request', (request) => {
		expect(request.url().startsWith('http://127.0.0.1:4180/'), request.url()).toBe(true)
	})
})

test('opens the sample library with the demo notice', async ({ page }) => {
	await page.goto('/')
	await expect(page.getByText('Avenvail demo')).toBeVisible()
	await expect(page.getByTestId('folder-list').getByText('Photos', { exact: true })).toBeVisible()
	await expect(page.getByText('Garden plan 2027.pdf')).toBeVisible()
	await page.getByPlaceholder('Search files…').fill('tag:receipts')
	await expect(page.getByText('3 matching files')).toBeVisible()
	await page.getByPlaceholder('Search files…').fill('')
	await page.getByTestId('folder-list').getByText('Photos', { exact: true }).click()
	await expect(page.getByText('Dog on the pier.jpg')).toBeVisible()
})

test('plays the sample meeting with its transcript and meeting notes', async ({ page }) => {
	await page.goto('/')
	await page.getByPlaceholder('Search files…').fill('drip irrigation')
	await page.getByTestId('file-list').getByTestId('file-card').filter({ hasText: 'Garden planning call.mp3' }).click()
	const detail = page.getByTestId('file-detail')
	await expect(detail).toContainText('Meetings / Planning')
	await detail.getByRole('tab', { name: 'Transcript' }).click()
	await expect(detail.getByTestId('transcript')).toContainText('I\'ll order the drip irrigation kit before Friday.')
	await expect(detail.locator('track[kind="captions"]')).toHaveCount(1)
})

test('shows simulated steps in workflow runs', async ({ page }) => {
	await page.goto('/automations')
	await page.getByText('Make images searchable').click()
	await page.getByRole('tab', { name: 'Runs' }).click()
	await page.getByRole('row').nth(1).getByText('Succeeded').click()
	await expect(page.getByTestId('simulated-badge').first()).toBeVisible()
})

test('runs a new workflow on an upload and resets', async ({ page }) => {
	await page.goto('/automations')
	await page.getByRole('button', { name: 'New workflow' }).click()
	await page.getByRole('dialog').getByRole('textbox').first().fill('Tag new uploads')
	await page.getByText('Run manually').click()
	await page.getByRole('option', { name: /File uploaded/ }).click()
	await page.getByRole('button', { name: 'Create' }).click()
	await page.getByRole('button', { name: 'Add step' }).click()
	await page.keyboard.type('add tags')
	await page.keyboard.press('Enter')
	await page.getByRole('textbox', { name: 'Tag names' }).fill('fresh')
	await page.keyboard.press('Enter')
	const id = new URL(page.url()).pathname.split('/').at(-1)
	await expect.poll(() => page.evaluate(async path => JSON.stringify(await (await fetch(path)).json()), `/api/v1/workflows/${id}`)).toContain('fresh')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await page.getByTestId('workflow-publish').click()
	const active = page.getByTestId('workflow-enabled')
	await expect(active).toBeEnabled()
	await active.click()
	await expect(active).toBeChecked()

	await page.goto('/')
	await page.locator('input[type=file]').first().setInputFiles({ name: 'hello.txt', mimeType: 'text/plain', buffer: Buffer.from('hello') })
	await page.getByRole('button', { name: 'Open', exact: true }).click()
	await expect(page.getByText('fresh', { exact: true }).filter({ visible: true }).first()).toBeVisible({ timeout: 10_000 })

	await page.getByRole('button', { name: 'Reset demo' }).click()
	await page.getByRole('dialog').getByRole('button', { name: 'Reset demo' }).click()
	await expect(page.getByTestId('folder-list').getByText('Photos', { exact: true })).toBeVisible()
	await expect(page.getByText('hello.txt')).toHaveCount(0)
})

test('builds and tests a workflow that starts from an email', async ({ page }) => {
	await page.goto('/automations')
	await page.getByRole('button', { name: 'New workflow' }).click()
	await page.getByRole('dialog').getByRole('textbox').first().fill('File receipts from email')
	await page.getByText('Run manually').click()
	await page.getByRole('option', { name: /Email received/ }).click()
	await page.getByRole('button', { name: 'Create' }).click()
	await page.getByLabel('Workflow canvas').getByText('Email received').click()
	await page.getByRole('button', { name: 'Connection *' }).click()
	await page.getByRole('option', { name: /Family mail/ }).click()
	await page.getByRole('button', { name: 'Folder *' }).click()
	await page.getByRole('option', { name: 'Receipts' }).click()
	await page.getByRole('button', { name: 'Add step' }).click()
	await page.keyboard.type('save file')
	await page.keyboard.press('Enter')
	await expect(page.getByTestId('step-settings')).toContainText('Message')
	await page.getByRole('button', { name: 'Add step' }).click()
	await page.keyboard.type('save email attachments')
	await page.keyboard.press('Enter')
	await expect(page.getByTestId('step-settings')).toContainText('Message')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await page.getByRole('button', { name: 'Test', exact: true }).click()
	await expect(page.getByTestId('test-file')).toContainText('Sample email')
	await page.getByTestId('test-start').click()
	await expect(page.getByTestId('test-status')).toContainText('Test: Succeeded')
	await page.getByRole('button', { name: 'Test', exact: true }).click()
	await page.getByTestId('test-browse-mailbox').click()
	await page.getByTestId('preview-email').filter({ hasText: 'Photos from Sunday' }).getByTestId('preview-test').click()
	await expect(page.getByTestId('test-file')).toContainText('Photos from Sunday')
	await page.getByTestId('test-start').click()
	await expect(page.getByTestId('test-status')).toContainText('Test: Succeeded')
})

test('shows connections as read-only', async ({ page }) => {
	await page.goto('/automations/connections')
	await page.getByTestId('connection-more').first().click()
	await expect(page.getByRole('menuitem', { name: 'Details', exact: true })).toBeVisible()
	await expect(page.getByRole('menuitem', { name: 'Delete', exact: true })).toHaveCount(0)
	await page.keyboard.press('Escape')
	await page.getByRole('button', { name: /New connection|Add connection/ }).first().click()
	await page.getByRole('dialog').getByRole('option').first().click()
	await expect(page.getByTestId('demo-connections-notice')).toBeVisible()
	await expect(page.getByTestId('connection-name')).toBeDisabled()
	await expect(page.getByTestId('connection-save')).toBeDisabled()
})

test('shows server settings without letting the visitor use them', async ({ page }) => {
	await page.goto('/settings/imports/new')
	await expect(page.getByTestId('demo-settings-notice')).toBeVisible()
	await expect(page.getByTestId('import-source').getByRole('radio').first()).toBeDisabled()
	await page.goto('/settings/security')
	await expect(page.getByTestId('demo-settings-notice')).toBeVisible()
	for (const name of ['Change password', 'Add passkey', 'Enable']) await expect(page.getByRole('button', { name, exact: true })).toBeDisabled()
	await page.goto('/settings/authentication')
	await expect(page.getByTestId('demo-settings-notice')).toBeVisible()
	await expect(page.getByTestId('sso-status')).toHaveText('Disabled')
	await expect(page.getByTestId('proxy-status')).toHaveText('Disabled')
	await page.goto('/settings/tags')
	await expect(page.getByTestId('demo-settings-notice')).toHaveCount(0)
})

test('explains share pages instead of showing a broken link', async ({ page }) => {
	await page.goto('/s/some-share')
	await expect(page.getByTestId('demo-public-page')).toBeVisible()
})

for (const viewport of [{ width: 1280, height: 720 }, { width: 390, height: 844 }, { width: 844, height: 390 }]) {
	test(`fits a tall image inside the preview at ${viewport.width}x${viewport.height}`, async ({ page }) => {
		await page.setViewportSize(viewport)
		await page.goto('/')
		await page.getByPlaceholder('Search files…').fill('receipt-greenway')
		const name = page.getByText('receipt-greenway-hardware.png').first()
		if (viewport.width < 640 || viewport.height < 640) {
			await name.click()
			await page.getByRole('button', { name: 'Open full-screen preview' }).click()
		}
		else {
			await name.dblclick()
		}
		const image = page.getByTestId('file-preview').getByRole('img', { name: 'receipt-greenway-hardware.png' })
		await expect(image).toBeVisible()
		await expect.poll(() => image.evaluate((img: HTMLImageElement) => img.complete && img.naturalHeight)).toBeGreaterThan(0)
		const box = (await image.boundingBox())!
		const header = (await page.getByTestId('file-preview').locator('header').boundingBox())!
		expect(box.y).toBeGreaterThanOrEqual(header.y + header.height)
		expect(box.y + box.height).toBeLessThanOrEqual(viewport.height)
		expect(box.x).toBeGreaterThanOrEqual(0)
		expect(box.x + box.width).toBeLessThanOrEqual(viewport.width)
	})
}
