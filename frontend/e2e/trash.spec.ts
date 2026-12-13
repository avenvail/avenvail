import { randomBytes } from 'node:crypto'
import { expect, test } from './base'
import { confirmIdentity, openSection } from './helpers'

const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
const headers = { 'X-Avenvail-Request': '1', 'Origin': origin }

test('trash, restore with links kept off, delete forever and empty trash', async ({ page: admin, browser, request }) => {
	const run = `${Date.now().toString(36)}-${randomBytes(3).toString('hex')}`
	const name = `e2e-${run}-trash.txt`
	const other = `e2e-${run}-trash-other.txt`

	// Use a dedicated member so "Empty trash" only clears this user's trash and never wipes concurrent admin tests.
	await confirmIdentity(admin)
	const created = await admin.request.post('/api/v1/users', { headers, data: { userName: `e2e-${run}-trash` } })
	expect(created.status()).toBe(201)
	const { setupUrl, user } = await created.json()

	let context: Awaited<ReturnType<typeof browser.newContext>> | undefined
	try {
		context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
		const page = await context.newPage()
		const memberPassword = 'e2e trash member passphrase'
		await page.goto(new URL(setupUrl).pathname + new URL(setupUrl).hash)
		await page.getByLabel('New password', { exact: true }).fill(memberPassword)
		await page.getByLabel('Confirm new password').fill(memberPassword)
		await page.getByRole('button', { name: 'Set password and sign in' }).click()
		await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()

		await page.getByTestId('file-input').setInputFiles([
			{ name, mimeType: 'text/plain', buffer: Buffer.from('trash me\n') },
			{ name: other, mimeType: 'text/plain', buffer: Buffer.from('trash me too\n') },
		])
		const list = page.getByTestId('file-list')
		await list.getByRole('button', { name: name }).click()
		const detail = page.getByTestId('file-detail')
		await openSection(detail, 'shares')
		await detail.getByRole('button', { name: 'Create share link' }).click()
		await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
		await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
		const shareUrl = new URL((await detail.getByTestId('share-list').locator('code').first().textContent())!.trim())

		await detail.getByRole('button', { name: 'File actions' }).click()

		await page.getByRole('menuitem', { name: 'Delete' }).click()
		const confirm = page.getByRole('dialog', { name: 'Move to trash?' })
		await expect(confirm.getByText('stays off even if you restore the file')).toBeVisible()
		await confirm.getByRole('button', { name: 'Move to trash' }).click()
		await expect(detail).toBeHidden()
		expect((await request.get(`${shareUrl.pathname}/raw`)).status()).toBe(404)

		await list.getByRole('button', { name: other }).click()
		await detail.getByRole('button', { name: 'File actions' }).click()
		await page.getByRole('menuitem', { name: 'Delete' }).click()
		await page.getByRole('dialog', { name: 'Move to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
		await expect(detail).toBeHidden()

		await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Trash' }).click()
		const table = page.getByTestId('trash-items')
		const row = table.getByRole('row').filter({ hasText: name })
		await expect(row.getByText('1 link was turned off')).toBeVisible()

		await row.getByRole('button', { name: `Restore ${name}` }).click()
		await expect(row).toBeHidden()
		await page.getByRole('link', { name: 'Open' }).click()
		await expect(detail.getByTestId('file-name')).toHaveText(name)
		await openSection(detail, 'shares')
		await expect(detail.getByTestId('share-list')).toBeHidden()
		await detail.getByRole('button', { name: 'Show revoked links (1)' }).click()
		await expect(detail.getByTestId('share-list').getByText(/^Revoked /)).toBeVisible()
		expect((await request.get(`${shareUrl.pathname}/raw`)).status()).toBe(404)

		await page.goto('/trash')
		const otherRow = table.getByRole('row').filter({ hasText: other })
		await otherRow.getByRole('button', { name: `Delete ${other} for good` }).click()
		await page.getByRole('dialog', { name: 'Delete for good?' }).getByRole('button', { name: 'Delete forever' }).click()
		await expect(otherRow).toBeHidden()

		await page.goto('/')
		await list.getByRole('button', { name: name }).click()
		await detail.getByRole('button', { name: 'File actions' }).click()
		await page.getByRole('menuitem', { name: 'Delete' }).click()
		await page.getByRole('dialog', { name: 'Move to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
		await page.goto('/trash')
		await page.getByRole('button', { name: 'Empty trash' }).click()
		await page.getByRole('dialog', { name: 'Empty trash?' }).getByRole('button', { name: 'Empty trash' }).click()
		await expect(page.getByText('Trash is empty')).toBeVisible()
	}
	finally {
		try {
			await context?.close()
		}
		finally {
			await confirmIdentity(admin)
			const deleted = await admin.request.delete(`/api/v1/users/${user.id}`, { headers })
			expect(deleted.ok(), `DELETE /api/v1/users/${user.id}: ${deleted.status()}`).toBeTruthy()
		}
	}
})
