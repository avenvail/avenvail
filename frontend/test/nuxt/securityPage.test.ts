import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SecurityPage from '~/pages/settings/security.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => fn as Fn

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	for (const fn of [Api.getSignInMethods, Api.getTwoFactorStatus, Api.listPasskeys, Api.changePassword, Api.setupTwoFactor, Api.enableTwoFactor, Api.replaceRecoveryCodes]) mocked(fn).mockReset()
	for (const key of ['sign-in-methods', 'two-factor', 'passkeys']) clearNuxtData(key)
})

async function mount(options: { twoFactor?: boolean, passkeys?: number, sso?: { name: string, linked: boolean } | null } = {}) {
	mocked(Api.getSignInMethods).mockResolvedValue({ data: { hasPassword: true, passwordLogin: true, sso: options.sso ?? null } })
	mocked(Api.getTwoFactorStatus).mockResolvedValue({ data: { enabled: !!options.twoFactor, recoveryCodesLeft: 10, available: true } })
	mocked(Api.listPasskeys).mockResolvedValue({ data: { items: Array.from({ length: options.passkeys ?? 0 }, (_, i) => ({ id: `p${i}`, name: `Laptop ${i}`, createdAt: '2026-12-01T00:00:00Z', backedUp: false })) } })
	const wrapper = await mountSuspended(SecurityPage, { attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

const row = (id: string) => document.body.querySelector(`[data-testid="${id}"]`)
const codes = Array.from({ length: 10 }, (_, i) => `code-${i}`)

function button(text: string, root: ParentNode = document.body) {
	return [...root.querySelectorAll('button')].find(b => b.textContent?.trim() === text)
}

function fill(input: HTMLInputElement, value: string) {
	input.value = value
	input.dispatchEvent(new Event('input'))
}

async function submitDialog(formId: string, values: string[]) {
	await vi.waitFor(() => expect(document.body.querySelector(`form#${formId}`)).not.toBeNull())
	const inputs = [...document.body.querySelectorAll<HTMLInputElement>(`form#${formId} input:not([hidden]):not([type="checkbox"]):not([readonly])`)]
	values.forEach((v, i) => fill(inputs[i]!, v))
	document.body.querySelector<HTMLFormElement>(`form#${formId}`)!.requestSubmit()
}

describe('sign-in and security page', () => {
	it('shows each method as a row and keeps the password form closed', async () => {
		await mount()
		expect(row('password-row')?.textContent).toContain('Configured')
		expect(row('passkeys-row')?.textContent).toContain('None registered')
		expect(row('two-factor-row')?.textContent).toContain('Disabled')
		expect(row('sso-row')).toBeNull()
		expect(document.body.querySelector('[data-testid="passkey-list"]')).toBeNull()
		expect(document.body.querySelector('input[type="password"]')).toBeNull()

		;[...row('password-row')!.querySelectorAll('button')].find(b => b.textContent?.includes('Change password'))!.click()
		await vi.waitFor(() => expect(document.body.querySelectorAll('[role="dialog"] input[type="password"]')).toHaveLength(3))
	})

	it('lists passkeys inside their row and shows enabled two-factor with Manage', async () => {
		await mount({ twoFactor: true, passkeys: 2 })
		expect(row('passkeys-row')?.textContent).toContain('2 registered')
		expect(row('passkeys-row')?.querySelectorAll('[data-testid="passkey-list"] li')).toHaveLength(2)
		expect(row('two-factor-row')?.textContent).toContain('Enabled')
		expect([...row('two-factor-row')!.querySelectorAll('button')].map(b => b.textContent?.trim())).toContain('Manage')
	})

	it('shows the single sign-on link when the server has it', async () => {
		await mount({ sso: { name: 'Pocket ID', linked: true } })
		expect(row('sso-row')?.textContent).toContain('Linked')
	})
	it('shows two-factor after an SSO-only account sets its first password', async () => {
		mocked(Api.getSignInMethods)
			.mockResolvedValueOnce({ data: { hasPassword: false, passwordLogin: true, sso: { name: 'Pocket ID', linked: true } } })
			.mockResolvedValue({ data: { hasPassword: true, passwordLogin: true, sso: { name: 'Pocket ID', linked: true } } })
		mocked(Api.getTwoFactorStatus)
			.mockResolvedValueOnce({ data: { enabled: false, recoveryCodesLeft: 0, available: false } })
			.mockResolvedValue({ data: { enabled: false, recoveryCodesLeft: 0, available: true } })
		mocked(Api.listPasskeys).mockResolvedValue({ data: { items: [] } })
		mocked(Api.changePassword).mockResolvedValue({ data: null })
		mounted.push(await mountSuspended(SecurityPage, { attachTo: document.body }))
		expect(row('password-row')?.textContent).toContain('Not set')
		expect(row('two-factor-row')).toBeNull()

		button('Set password', row('password-row')!)!.click()
		await submitDialog('password-form', ['a long enough passphrase', 'a long enough passphrase'])
		await vi.waitFor(() => expect(row('two-factor-row')?.textContent).toContain('Disabled'))
		expect(row('password-row')?.textContent).toContain('Configured')
	})

	it('keeps new recovery codes on screen when the status refresh after enrolling fails', async () => {
		await mount()
		mocked(Api.getTwoFactorStatus).mockReset().mockRejectedValue(new Error('offline'))
		mocked(Api.setupTwoFactor).mockResolvedValue({ data: { sharedKey: 'ABCD EFGH', uri: 'otpauth://totp/Avenvail:admin?secret=ABCDEFGH' } })
		mocked(Api.enableTwoFactor).mockResolvedValue({ data: { codes } })

		button('Enable', row('two-factor-row')!)!.click()
		await submitDialog('two-factor-setup', ['123456'])
		await vi.waitFor(() => expect(mocked(Api.getTwoFactorStatus)).toHaveBeenCalled())
		await new Promise(resolve => setTimeout(resolve, 100))
		expect(document.body.querySelectorAll('[data-testid="recovery-codes"] li')).toHaveLength(10)
	})

	it('keeps regenerated recovery codes on screen when the status refresh fails', async () => {
		await mount({ twoFactor: true })
		mocked(Api.getTwoFactorStatus).mockReset().mockRejectedValue(new Error('offline'))
		mocked(Api.replaceRecoveryCodes).mockResolvedValue({ data: { codes } })

		button('Manage', row('two-factor-row')!)!.click()
		await vi.waitFor(() => expect(button('New recovery codes')).toBeTruthy())
		button('New recovery codes')!.click()
		const dialog = await vi.waitFor(() => {
			const found = [...document.body.querySelectorAll('[role="dialog"]')].find(d => d.textContent?.includes('Get new recovery codes?'))
			expect(found).toBeTruthy()
			return found!
		})
		button('New recovery codes', dialog)!.click()
		await vi.waitFor(() => expect(mocked(Api.getTwoFactorStatus)).toHaveBeenCalled())
		await new Promise(resolve => setTimeout(resolve, 100))
		expect(document.body.querySelectorAll('[data-testid="recovery-codes"] li')).toHaveLength(10)
	})
})
