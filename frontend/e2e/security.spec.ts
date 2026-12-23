import { createHmac } from 'node:crypto'
import { expect, test } from './base'
import { confirmIdentity } from './helpers'

const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
const headers = { 'X-Avenvail-Request': '1', 'Origin': origin }

function totp(key: string): string {
	const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
	let bits = ''
	for (const c of key.replace(/\s/g, '').toUpperCase()) bits += alphabet.indexOf(c).toString(2).padStart(5, '0')
	const bytes = Buffer.from(bits.match(/.{8}/g)!.map(b => parseInt(b, 2)))
	const counter = Buffer.alloc(8)
	counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)))
	const hash = createHmac('sha1', bytes).update(counter).digest()
	const offset = hash[hash.length - 1]! & 0x0f
	return ((hash.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).toString().padStart(6, '0')
}

test('a member adds a passkey, turns on two-factor and signs in both ways', async ({ page, browser }) => {
	const name = `e2e-${Date.now().toString(36)}-secure`
	const password = 'e2e member passphrase'
	await confirmIdentity(page)
	const created = await page.request.post('/api/v1/users', { headers, data: { userName: name } })
	const { setupUrl, user } = await created.json()

	const context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const member = await context.newPage()
	const cdp = await context.newCDPSession(member)
	await cdp.send('WebAuthn.enable')
	await cdp.send('WebAuthn.addVirtualAuthenticator', {
		options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true },
	})

	await member.goto(new URL(setupUrl).pathname + new URL(setupUrl).hash)
	await member.getByLabel('New password', { exact: true }).fill(password)
	await member.getByLabel('Confirm new password').fill(password)
	await member.getByRole('button', { name: 'Set password and sign in' }).click()
	await expect(member.getByRole('button', { name: 'Upload' })).toBeVisible()

	await member.goto('/settings/security')
	await context.clearCookies({ name: 'avenvail_confirmed' })
	await member.getByRole('button', { name: 'Add passkey' }).click()
	const confirmByPassword = member.getByRole('dialog', { name: 'Confirm it\'s you' })
	await confirmByPassword.getByLabel('Current password').fill(password)
	await confirmByPassword.getByRole('button', { name: 'Confirm' }).click()
	await expect(confirmByPassword).toBeHidden()
	const add = member.getByRole('dialog', { name: 'Add a passkey' })
	await add.getByLabel('Name').fill('Test laptop')
	await add.getByRole('button', { name: 'Continue' }).click()
	await expect(member.getByTestId('passkey-list').getByText('Test laptop')).toBeVisible()

	await context.clearCookies({ name: 'avenvail_confirmed' })
	await member.getByTestId('two-factor-row').getByRole('button', { name: 'Enable' }).click()
	const confirmByPasskey = member.getByRole('dialog', { name: 'Confirm it\'s you' })
	await confirmByPasskey.getByRole('button', { name: 'Use a passkey' }).click()
	await expect(confirmByPasskey).toBeHidden()
	const setup = member.getByRole('dialog', { name: 'Set up two-factor authentication' })
	await expect(setup.getByRole('img', { name: 'QR code for your authenticator app' })).toBeVisible()
	const key = await setup.getByTestId('two-factor-key').inputValue()
	await setup.getByLabel('Code', { exact: true }).fill(totp(key))
	await setup.getByRole('button', { name: 'Turn on' }).click()
	const codes = member.getByTestId('recovery-codes').locator('li')
	await expect(codes).toHaveCount(10)
	const recovery = (await codes.first().textContent())!.trim()
	const secondRecovery = (await codes.nth(1).textContent())!.trim()
	await member.getByRole('button', { name: 'I\'ve saved them' }).click()
	await expect(member.getByTestId('two-factor-row').getByText('Enabled')).toBeVisible()
	await member.getByTestId('two-factor-row').getByRole('button', { name: 'Manage' }).click()
	await expect(member.getByRole('dialog', { name: 'Two-factor authentication' }).getByText('10 recovery codes left')).toBeVisible()
	await member.keyboard.press('Escape')

	await member.getByRole('button', { name }).click()
	await member.getByRole('menuitem', { name: 'Sign out' }).click()
	await member.getByLabel('User name').fill(name)
	await member.getByLabel('Password').fill(password)
	await member.getByRole('button', { name: 'Sign in', exact: true }).click()
	await expect(member.getByRole('heading', { name: 'Two-factor authentication' })).toBeVisible()
	await member.getByRole('button', { name: 'Use a recovery code' }).click()
	await member.getByLabel('Recovery code').fill(recovery)
	await member.getByRole('button', { name: 'Verify' }).click()
	await expect(member.getByRole('button', { name: 'Upload' })).toBeVisible()

	await member.getByRole('button', { name }).click()
	await member.getByRole('menuitem', { name: 'Sign out' }).click()
	await member.getByRole('button', { name: 'Use a passkey' }).click()
	await expect(member.getByRole('button', { name: 'Upload' })).toBeVisible()

	await page.goto('/settings/users')
	const row = page.getByTestId('user-list').locator('li', { hasText: name })
	await expect(row.getByText('2FA')).toBeVisible()
	await expect(row.getByText('1 passkey')).toBeVisible()

	await member.goto('/settings/security')
	await context.clearCookies({ name: 'avenvail_confirmed' })
	const confirmAgain = member.getByRole('dialog', { name: 'Confirm it\'s you' })
	await member.getByTestId('two-factor-row').getByRole('button', { name: 'Manage' }).click()
	await member.getByRole('dialog', { name: 'Two-factor authentication' }).getByRole('button', { name: 'Turn off' }).click()
	const turnOff = member.getByRole('dialog', { name: 'Turn off two-factor authentication?' })
	await turnOff.getByRole('button', { name: 'Turn off' }).click()
	await confirmAgain.getByLabel('Current password').fill(password)
	await confirmAgain.getByLabel('Authenticator or recovery code').fill(secondRecovery)
	await confirmAgain.getByRole('button', { name: 'Confirm' }).click()
	await expect(member.getByTestId('two-factor-row').getByText('Disabled')).toBeVisible()

	await member.getByRole('button', { name }).click()
	await member.getByRole('menuitem', { name: 'Sign out' }).click()
	for (let i = 0; i < 5; i++) {
		expect((await member.request.post('/api/v1/auth/login', { headers, data: { userName: name, password: 'wrong password!' } })).status()).toBe(401)
	}
	expect((await member.request.post('/api/v1/auth/login', { headers, data: { userName: name, password } })).status()).toBe(401)
	await member.getByRole('button', { name: 'Use a passkey' }).click()
	await expect(member.getByRole('button', { name: 'Upload' })).toBeVisible()

	await member.goto('/settings/security')
	await context.clearCookies({ name: 'avenvail_confirmed' })
	await member.getByRole('button', { name: 'Actions for Test laptop' }).click()
	await member.getByRole('menuitem', { name: 'Remove' }).click()
	await member.getByRole('dialog', { name: 'Remove Test laptop?' }).getByRole('button', { name: 'Remove' }).click()
	await confirmAgain.getByRole('button', { name: 'Use a passkey' }).click()
	await expect(member.getByTestId('passkeys-row').getByText('None registered')).toBeVisible()
	await context.close()
	expect((await page.request.delete(`/api/v1/users/${user.id}`, { headers })).ok()).toBeTruthy()
})
