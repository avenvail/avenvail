import { expect, test } from './base'
import { password as adminPassword } from './helpers'

test('an admin adds a member who sets a password from the link, then deletes them', async ({ page, browser }) => {
	const name = `e2e-${Date.now().toString(36)}-member`
	const password = 'e2e member passphrase'
	await page.goto('/settings/users')
	await page.context().clearCookies({ name: 'avenvail_confirmed' })
	await page.getByRole('button', { name: 'Add user' }).click()
	const add = page.getByRole('dialog', { name: 'Add user' })
	await add.getByLabel('User name').fill(name)
	await add.getByRole('button', { name: 'Create user' }).click()
	const confirmIdentity = page.getByRole('dialog', { name: 'Confirm it\'s you' })
	await confirmIdentity.getByLabel('Current password').fill(adminPassword)
	await confirmIdentity.getByRole('button', { name: 'Confirm' }).click()
	await expect(confirmIdentity).toBeHidden()
	const linkDialog = page.getByRole('dialog', { name: `Send ${name} their setup link` })
	const link = await linkDialog.getByTestId('setup-link').inputValue()
	await linkDialog.getByRole('button', { name: 'Done' }).click()
	const row = page.getByTestId('user-list').locator('li', { hasText: name })
	await expect(row.getByText('Invite pending')).toBeVisible()

	const member = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const memberPage = await member.newPage()
	await memberPage.goto(new URL(link).pathname + new URL(link).hash)
	await expect(memberPage.getByRole('heading', { name: `Welcome, ${name}` })).toBeVisible()
	await expect(memberPage).toHaveURL(/\/join$/)
	await memberPage.getByLabel('New password', { exact: true }).fill(password)
	await memberPage.getByLabel('Confirm new password').fill(password)
	await memberPage.getByRole('button', { name: 'Set password and sign in' }).click()
	await expect(memberPage.getByRole('button', { name: 'Upload' })).toBeVisible()

	await memberPage.goto('/settings/security')
	await expect(memberPage.getByRole('link', { name: 'Users' })).toHaveCount(0)
	await memberPage.goto('/settings/users')
	await expect(memberPage).toHaveURL(/\/$/)

	await memberPage.goto(new URL(link).pathname + new URL(link).hash)
	await expect(memberPage.getByText('This link doesn\'t work anymore')).toBeVisible()
	await member.close()

	await page.reload()
	await expect(row.getByText('Invite pending')).toHaveCount(0)
	await row.getByRole('button', { name: `Actions for ${name}` }).click()
	await page.getByRole('menuitem', { name: 'Delete' }).click()
	const confirm = page.getByRole('dialog', { name: `Delete ${name}?` })
	await confirm.getByLabel(`Type ${name} to confirm`).fill(name)
	await confirm.getByRole('button', { name: 'Delete user and files' }).click()
	await expect(page.getByTestId('user-list').getByText(name)).toHaveCount(0)
})
