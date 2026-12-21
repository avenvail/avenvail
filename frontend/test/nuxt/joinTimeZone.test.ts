import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import JoinPage from '~/pages/join.vue'
import { browserZone, timeZoneList } from './helpers'

const mocked = (fn: unknown) => fn as ReturnType<typeof vi.fn>

beforeEach(() => {
	mocked(Api.getSignInOptions).mockResolvedValue({ data: { passwordLogin: true, sso: { name: 'Pocket ID' } } })
	mocked(Api.listTimeZones).mockResolvedValue(timeZoneList())
})

afterEach(() => {
	clearNuxtState()
	clearNuxtData('sign-in-options')
	for (const fn of [Api.getSignInOptions, Api.listTimeZones, Api.checkAccountSetup, Api.prepareAccountSetupSso, Api.completeAccountSetup]) mocked(fn).mockReset()
})

describe('account setup time zone', () => {
	it('includes the suggested time zone when an invited member chooses SSO', async () => {
		mocked(Api.checkAccountSetup).mockResolvedValue({ data: { userName: 'member', isNew: true } })
		mocked(Api.prepareAccountSetupSso).mockRejectedValue(new Error('offline'))
		const wrapper = await mountSuspended(JoinPage)
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		await wrapper.findAll('button').find(button => button.text().includes('Pocket ID'))!.trigger('click')
		expect(Api.prepareAccountSetupSso).toHaveBeenCalledWith({ body: expect.objectContaining({ timeZone: browserZone }) })
		wrapper.unmount()
	})

	it('does not ask for or change the zone during a password reset', async () => {
		mocked(Api.checkAccountSetup).mockResolvedValue({ data: { userName: 'member', isNew: false } })
		mocked(Api.completeAccountSetup).mockRejectedValue(new Error('offline'))
		const wrapper = await mountSuspended(JoinPage)
		await vi.waitFor(() => expect(wrapper.find('form').exists()).toBe(true))
		expect(wrapper.text()).not.toContain('Time zone')
		for (const input of wrapper.findAll('input[type="password"]')) await input.setValue('new member passphrase')
		await wrapper.get('form').trigger('submit')
		expect(Api.completeAccountSetup).toHaveBeenCalledWith({ body: expect.objectContaining({ timeZone: undefined }) })
		wrapper.unmount()
	})
})
