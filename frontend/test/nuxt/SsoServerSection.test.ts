import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SsoServerSection from '~/components/account/SsoServerSection.vue'
import * as Api from '~/api/generated'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const getSsoConfiguration = vi.mocked(Api.getSsoConfiguration) as unknown as Mock

const off: Api.SsoConfiguration = {
	enabled: false,
	callbackUrl: 'https://files.example.com/api/v1/auth/sso/callback',
	signInUrl: 'https://files.example.com/api/v1/auth/sso/start',
	displayName: null,
	authority: null,
	clientId: null,
	clientSecretSet: false,
	scopes: [],
	autoCreateUsers: false,
	allowedGroups: [],
	passwordLogin: true,
	linkedUsers: 0,
}

afterEach(() => {
	getSsoConfiguration.mockReset()
	clearNuxtData('sso-configuration')
})

describe('single sign-on server section', () => {
	it('explains how to turn it on and gives the redirect URI when it is off', async () => {
		getSsoConfiguration.mockResolvedValue({ data: off })
		const wrapper = await mountSuspended(SsoServerSection)
		expect(wrapper.text()).toContain('Single sign-on is off on this server')
		expect(wrapper.find<HTMLInputElement>('[data-testid="sso-callback-url"]').element.value).toBe(off.callbackUrl)
		expect(wrapper.find('[data-testid="sso-server-settings"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="docs-link"]').attributes('href')).toMatch(/\/self-hosting\/single-sign-on$/)
	})

	it('lists the provider settings when it is on', async () => {
		getSsoConfiguration.mockResolvedValue({ data: {
			...off,
			enabled: true,
			displayName: 'Pocket ID',
			authority: 'https://id.example.com',
			clientId: 'avenvail',
			clientSecretSet: true,
			scopes: ['openid', 'profile', 'email', 'groups'],
			allowedGroups: ['family'],
			linkedUsers: 2,
		} })
		const wrapper = await mountSuspended(SsoServerSection)
		const settings = wrapper.find('[data-testid="sso-server-settings"]').text()
		expect(wrapper.text()).toContain('People can sign in with Pocket ID')
		expect(settings).toContain('https://id.example.com')
		expect(settings).toContain('Confidential, with a client secret')
		expect(settings).toContain('family')
		expect(settings).toContain('2 accounts')
		expect(wrapper.findAll<HTMLInputElement>('input').map(i => i.element.value)).toEqual([off.callbackUrl, off.signInUrl])
	})
})
