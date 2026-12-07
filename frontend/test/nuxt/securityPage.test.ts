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
	for (const fn of [Api.getSignInMethods, Api.getTwoFactorStatus, Api.listPasskeys]) mocked(fn).mockReset()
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
})
