import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AuthenticationPage from '~/pages/settings/authentication.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getSsoConfiguration = Api.getSsoConfiguration as unknown as Fn
const getTrustedHeaderConfiguration = Api.getTrustedHeaderConfiguration as unknown as Fn

const proxyOff = { enabled: false, fromTrustedProxy: false, peerAddress: null, headerUser: null, userHeader: 'Remote-User', groupsHeader: null, trustedProxies: [], autoCreateUsers: false, allowedGroups: [], adminGroups: [], logoutUrl: null, disablePasswordLogin: false }

afterEach(() => {
	getSsoConfiguration.mockReset()
	getTrustedHeaderConfiguration.mockReset()
	clearNuxtData('authentication-configuration')
})

describe('authentication settings page', () => {
	it('says when the configuration could not be loaded, and retries', async () => {
		getSsoConfiguration
			.mockRejectedValueOnce(new Error('offline'))
			.mockResolvedValue({ data: { enabled: false, callbackUrl: 'https://files.example.com/api/v1/auth/sso/callback', displayName: null, issuer: null } })
		getTrustedHeaderConfiguration.mockResolvedValue({ data: proxyOff })
		const wrapper = await mountSuspended(AuthenticationPage)
		expect(wrapper.find('[data-testid="sso-overview"]').exists()).toBe(false)
		const alert = wrapper.find('[data-testid="authentication-error"]')
		expect(alert.text()).toContain('Couldn\'t load the authentication settings')

		await alert.findAll('button').find(b => b.text() === 'Retry')!.trigger('click')
		await vi.waitFor(() => expect(wrapper.find('[data-testid="sso-status"]').text()).toBe('Disabled'))
		expect(wrapper.find('[data-testid="proxy-status"]').text()).toBe('Disabled')
		expect(wrapper.find('[data-testid="authentication-error"]').exists()).toBe(false)
	})
})
