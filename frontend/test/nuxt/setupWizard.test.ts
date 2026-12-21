import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import SetupPage from '~/pages/setup.vue'
import * as Api from '~/api/generated'
import { browserZone, timeZoneList } from './helpers'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => fn as Fn

beforeEach(() => {
	mocked(Api.listTimeZones).mockResolvedValue(timeZoneList())
})

afterEach(() => {
	clearNuxtState()
	document.body.innerHTML = ''
	mocked(Api.listTimeZones).mockReset()
	for (const fn of [Api.completeSetup, Api.getMe, Api.getInstance, Api.createToken, Api.confirmIdentity, Api.getSignInOptions]) mocked(fn).mockReset()
})

function button(text: string) {
	return [...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === text)
}

function fill(input: HTMLInputElement, value: string) {
	input.value = value
	input.dispatchEvent(new Event('input'))
}

describe('setup wizard', () => {
	it('suggests the detected zone after a successful retry', async () => {
		mocked(Api.listTimeZones).mockRejectedValueOnce(new Error('offline'))
		const wrapper = await mountSuspended(SetupPage, { attachTo: document.body })
		await vi.waitFor(() => expect(button('Couldn’t load time zones. Try again')).toBeTruthy())
		expect(button('Create administrator')?.disabled).toBe(true)
		await wrapper.get('form').trigger('submit')
		expect(Api.completeSetup).not.toHaveBeenCalled()
		button('Couldn’t load time zones. Try again')!.click()
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		expect(button('Create administrator')?.disabled).toBe(false)
		wrapper.unmount()
	})

	it('asks to confirm identity when creating the ShareX token after the confirmation expired', async () => {
		mocked(Api.completeSetup).mockResolvedValue({ data: null })
		mocked(Api.getMe).mockResolvedValue({ data: { id: 'u1', name: 'admin', role: 'admin' } })
		mocked(Api.getInstance).mockRejectedValue(new Error('offline'))
		mocked(Api.getSignInOptions).mockResolvedValue({ data: { passwordLogin: true, sso: null } })
		mocked(Api.confirmIdentity).mockResolvedValue({ data: null })
		mocked(Api.createToken)
			.mockRejectedValueOnce({ data: { code: 'identity_confirmation_required', args: { password: true, code: false, passkey: false, sso: null } } })
			.mockResolvedValueOnce({ data: { id: 't1', name: 'ShareX', identifier: 'abc', scopes: ['upload:create'], createdAt: '2026-12-06T00:00:00Z', expiresAt: null, linkExpiresInDays: null, token: 'avn_secret' } })
		const wrapper = await mountSuspended(SetupPage, { attachTo: document.body })
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))

		const inputs = [...document.body.querySelectorAll<HTMLInputElement>('form input')]
		fill(inputs[0]!, 'bootstrap-secret')
		fill(inputs[1]!, 'admin')
		fill(inputs[2]!, 'a long enough passphrase')
		fill(inputs[3]!, 'a long enough passphrase')
		document.body.querySelector('form')!.requestSubmit()
		await vi.waitFor(() => expect(button('Continue')).toBeTruthy())
		expect(Api.completeSetup).toHaveBeenCalledWith({ body: expect.objectContaining({ timeZone: browserZone }) })
		button('Continue')!.click()
		await vi.waitFor(() => expect(button('Continue')).toBeTruthy())
		button('Continue')!.click()
		await vi.waitFor(() => expect(button('Create ShareX token')).toBeTruthy())

		button('Create ShareX token')!.click()
		await vi.waitFor(() => expect(document.body.querySelector('form#confirm-identity')).not.toBeNull())
		fill(document.body.querySelector<HTMLInputElement>('form#confirm-identity input[type="password"]')!, 'a long enough passphrase')
		document.body.querySelector<HTMLFormElement>('form#confirm-identity')!.requestSubmit()

		await vi.waitFor(() => expect(mocked(Api.createToken)).toHaveBeenCalledTimes(2))
		expect(mocked(Api.confirmIdentity)).toHaveBeenCalledWith({ body: { password: 'a long enough passphrase', code: null } })
		await vi.waitFor(() => expect([...document.body.querySelectorAll('input')].some(i => i.value === 'avn_secret')).toBe(true))
		wrapper.unmount()
	})
	async function finish(sso: { name: string } | null) {
		mocked(Api.completeSetup).mockResolvedValue({ data: null })
		mocked(Api.getMe).mockResolvedValue({ data: { id: 'u1', name: 'admin', role: 'admin' } })
		mocked(Api.getInstance).mockRejectedValue(new Error('offline'))
		mocked(Api.getSignInOptions).mockResolvedValue({ data: { passwordLogin: true, sso } })
		const wrapper = await mountSuspended(SetupPage, { attachTo: document.body })
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		const inputs = [...document.body.querySelectorAll<HTMLInputElement>('form input')]
		fill(inputs[0]!, 'bootstrap-secret')
		fill(inputs[1]!, 'admin')
		fill(inputs[2]!, 'a long enough passphrase')
		fill(inputs[3]!, 'a long enough passphrase')
		document.body.querySelector('form')!.requestSubmit()
		for (const label of ['Continue', 'Continue', 'Skip for now']) {
			await vi.waitFor(() => expect(button(label)).toBeTruthy())
			button(label)!.click()
		}
		await vi.waitFor(() => expect(document.body.textContent).toContain('You\'re all set'))
		return wrapper
	}

	it('points to single sign-on setup on the finish step while it is off', async () => {
		const wrapper = await finish(null)
		const note = document.body.querySelector('[data-testid="setup-sso"]')
		expect(note?.querySelector('a')?.getAttribute('href')).toBe('/settings/authentication')
		wrapper.unmount()
	})

	it('leaves the single sign-on note out once it is configured', async () => {
		const wrapper = await finish({ name: 'Pocket ID' })
		expect(document.body.querySelector('[data-testid="setup-sso"]')).toBeNull()
		wrapper.unmount()
	})
})
