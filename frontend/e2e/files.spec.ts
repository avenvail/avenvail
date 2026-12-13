import { expect, test } from './base'
import { openSection, signIn } from './helpers'

test('upload, search, rename, share, revoke and move to trash', async ({ page, request }) => {
	const run = Date.now().toString(36)
	const first = `e2e-${run}-notes.txt`
	const second = `e2e-${run}-log.txt`

	await signIn(page)

	await page.getByTestId('file-input').setInputFiles([
		{ name: first, mimeType: 'text/plain', buffer: Buffer.from('hello from playwright\n') },
		{ name: second, mimeType: 'text/plain', buffer: Buffer.from('second file\n') },
	])
	const list = page.getByTestId('file-list')
	await expect(list.getByText(first)).toBeVisible()
	await expect(list.getByText(second)).toBeVisible()

	await page.getByLabel('Search files').fill(`${run}-notes`)
	await expect(list.getByText(second)).toBeHidden()
	await expect(list.getByText(first)).toBeVisible()

	await list.getByRole('button', { name: first }).click()
	const detail = page.getByTestId('file-detail')
	await expect(detail.getByText('hello from playwright')).toBeVisible()

	const renamed = `e2e-${run}-renamed.txt`
	await detail.getByRole('button', { name: 'File actions' }).click()
	await page.getByRole('menuitem', { name: 'Rename' }).click()
	await detail.getByLabel('File name').fill(renamed)
	await detail.getByRole('button', { name: 'Save' }).click()
	await expect(detail.getByTestId('file-name')).toHaveText(renamed)

	await openSection(detail, 'shares')
	await detail.getByRole('button', { name: 'Create share link' }).click()
	const shareDialog = page.getByRole('dialog', { name: 'Create share link' })
	await expect(shareDialog.getByText('Anyone with the link', { exact: true })).toBeVisible()
	await shareDialog.getByRole('button', { name: 'Create link' }).click()
	await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
	const shares = detail.getByTestId('share-list')
	await expect(shares.getByText('Never expires', { exact: true })).toBeVisible()
	const shareUrl = (await shares.locator('code').first().textContent())!.trim()
	const raw = await request.get(`${new URL(shareUrl).pathname}/raw`)
	expect(raw.status()).toBe(200)
	expect(await raw.text()).toBe('hello from playwright\n')

	await shares.getByRole('button', { name: 'Link actions' }).click()
	await page.getByRole('menuitem', { name: 'Revoke link' }).click()
	await page.getByRole('dialog', { name: 'Revoke link?' }).getByRole('button', { name: 'Revoke' }).click()
	await expect(shares).toBeHidden()
	await detail.getByRole('button', { name: 'Show revoked links (1)' }).click()
	await expect(shares.getByText(/^Revoked /)).toBeVisible()
	expect((await request.get(`${new URL(shareUrl).pathname}/raw`)).status()).toBe(404)

	await detail.getByRole('button', { name: 'File actions' }).click()

	await page.getByRole('menuitem', { name: 'Delete' }).click()
	await page.getByRole('dialog', { name: 'Move to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
	await expect(detail).toBeHidden()
	await page.getByLabel('Search files').fill(run)
	await expect(list.getByText(second)).toBeVisible()
	await expect(list.getByText(renamed)).toBeHidden()
})

test('an upload over the size limit fails visibly and leaves no file', async ({ page }) => {
	await signIn(page)
	const info = await (await page.request.get('/api/v1/instance')).json() as { maxUploadBytes: number }
	test.skip(info.maxUploadBytes > 8 * 1024 * 1024, 'Run the server with a small Avenvail__MaxUploadBytes for this test.')

	const name = `e2e-${Date.now().toString(36)}-big.bin`
	await page.getByTestId('file-input').setInputFiles({ name, mimeType: 'application/octet-stream', buffer: Buffer.alloc(info.maxUploadBytes + 1024 * 1024) })
	await expect(page.getByTestId('upload-queue').getByText(/larger than this server's .+ upload limit/)).toBeVisible()
	await page.getByLabel('Search files').fill(name)
	await expect(page.getByRole('heading', { name: 'No matching files' })).toBeVisible()
})

test('sidebar navigation, settings routes and sign out', async ({ browser }) => {
	// Use a dedicated session so signing out does not close live streams for concurrent tests sharing .auth/admin.json.
	const context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const page = await context.newPage()
	try {
		await signIn(page)
		const nav = page.getByRole('navigation', { name: 'Main' })
		for (const heading of ['Library', 'Sharing', 'Automation']) await expect(nav.getByText(heading, { exact: true })).toBeVisible()
		await expect(nav.getByRole('link', { name: 'Settings' })).toHaveCount(0)
		await page.getByRole('navigation', { name: 'Secondary' }).getByRole('link', { name: 'Settings' }).click()
		await page.getByRole('navigation', { name: 'Settings' }).first().getByRole('link', { name: 'Storage' }).click()
		await expect(page).toHaveURL(/\/settings\/storage$/)
		await expect(page.getByRole('heading', { name: 'Storage' })).toBeVisible()

		await page.goto('/settings?tab=password')
		await expect(page).toHaveURL(/\/settings\/security$/)
		await expect(page.getByRole('heading', { name: 'Sign-in and security' })).toBeVisible()
		await page.goto('/settings/password')
		await expect(page).toHaveURL(/\/settings\/security$/)

		await nav.getByRole('link', { name: 'Files' }).click()
		await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()

		await page.getByRole('button', { name: 'admin' }).click()
		await page.getByRole('menuitem', { name: 'Sign out' }).click()
		await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible()
	}
	finally {
		await context.close()
	}
})

test('shared links page finds a link and revokes it', async ({ page, request }) => {
	await signIn(page)
	const name = `e2e-${Date.now().toString(36)}-shared.txt`
	await page.getByTestId('file-input').setInputFiles({ name, mimeType: 'text/plain', buffer: Buffer.from('shared\n') })
	await page.getByTestId('file-list').getByRole('button', { name: name }).click()
	await openSection(page.getByTestId('file-detail'), 'shares')
	await page.getByTestId('file-detail').getByRole('button', { name: 'Create share link' }).click()
	await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
	await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
	const url = (await page.getByTestId('share-list').locator('code').first().textContent())!.trim()

	await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Shared links' }).click()
	await page.getByRole('textbox', { name: 'Search shared links' }).fill(name)
	await expect(page).toHaveURL(/[?&]q=/)
	const table = page.getByTestId('shared-links')
	const row = table.getByRole('row').filter({ hasText: name })
	await expect(table.getByRole('row')).toHaveCount(2)
	await expect(row.getByText('Anyone with link', { exact: true })).toBeVisible()
	expect((await request.get(`${new URL(url).pathname}/raw`)).status()).toBe(200)

	await row.getByRole('checkbox', { name: `Select the link to ${name}` }).click()
	await page.getByTestId('shares-selection').getByRole('button', { name: 'Revoke' }).click()
	const revoked = page.waitForResponse(r => r.request().method() === 'POST' && r.url().includes('/api/v1/shares/revoke'))
	await page.getByRole('dialog', { name: 'Revoke 1 link?' }).getByRole('button', { name: 'Revoke' }).click()
	expect((await revoked).ok()).toBe(true)
	await expect(row).toBeHidden()
	expect((await request.get(`${new URL(url).pathname}/raw`)).status()).toBe(404)

	await page.getByRole('tab', { name: /^Inactive/ }).click()
	await expect(table.getByRole('row').filter({ hasText: name }).getByText('Revoked', { exact: true })).toBeVisible()
	await table.getByRole('row').filter({ hasText: name }).getByRole('link', { name }).click()
	await expect(page).toHaveURL(/[?&]file=/)
})

test('Ctrl+K finds files and settings pages', async ({ page }) => {
	const run = Date.now().toString(36)
	const name = `e2e-${run}-palette.txt`
	await signIn(page)
	await page.getByTestId('file-input').setInputFiles([{ name, mimeType: 'text/plain', buffer: Buffer.from('palette\n') }])
	await expect(page.getByTestId('file-card').filter({ hasText: name })).toBeVisible()

	await page.keyboard.press('ControlOrMeta+k')
	const palette = page.getByRole('dialog', { name: 'Search' })
	await palette.getByRole('textbox').fill(`${run}-palette`)
	await palette.getByRole('option').filter({ hasText: name }).click()
	await expect(page).toHaveURL(new RegExp(`preview=`))
	await expect(page.getByTestId('file-preview').getByTestId('preview-name')).toHaveText(name)
	await expect(page.getByTestId('file-preview').getByTestId('preview-text')).toContainText('palette')
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(name)

	const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(page.url()).origin }
	const folder = await page.request.post('/api/v1/folders', { headers, data: { name: `e2e-${run}-nest`, parentId: null } })
	expect(folder.status()).toBe(201)
	const folderId = (await folder.json()).id as string
	const nested = [`e2e-${run}-nested-1.txt`, `e2e-${run}-nested-2.txt`]
	for (const n of nested) {
		const res = await page.request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: n, mimeType: 'text/plain', buffer: Buffer.from(`${n}\n`) } } })
		expect(res.status()).toBe(201)
	}
	await page.keyboard.press('ControlOrMeta+k')
	await palette.getByRole('textbox').fill(`${run}-nested-1`)
	await palette.getByRole('option').filter({ hasText: nested[0] }).click()
	await expect(page).toHaveURL(new RegExp(`folder=${folderId}.*preview=|preview=.*folder=${folderId}`))
	const preview = page.getByTestId('file-preview')
	await expect(preview.getByTestId('preview-name')).toHaveText(nested[0]!)
	await expect(preview.getByTestId('preview-previous')).toBeVisible()
	await page.keyboard.press('ArrowLeft')
	await expect(preview.getByTestId('preview-name')).toHaveText(nested[1]!)
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('folder-heading')).toHaveText(`e2e-${run}-nest`)
	await expect(page.getByTestId('file-list').getByTitle(nested[1]!)).toBeVisible()

	await page.keyboard.press('ControlOrMeta+k')
	await palette.getByRole('textbox').fill('storage')
	await palette.getByRole('option').filter({ hasText: 'Storage' }).click()
	await expect(page).toHaveURL(/\/settings\/storage$/)
})
