import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it, vi } from 'vitest'
import SsoOverview from '~/components/settings/SsoOverview.vue'

const callbackUrl = 'https://files.example.com/api/v1/auth/sso/callback'

describe('single sign-on overview', () => {
	it('explains how to turn it on and keeps the redirect URI behind configuration details', async () => {
		const wrapper = await mountSuspended(SsoOverview, { props: { config: { enabled: false, callbackUrl, displayName: null, issuer: null } } })
		expect(wrapper.find('[data-testid="sso-status"]').text()).toBe('Disabled')
		expect(wrapper.text()).toContain('Single sign-on is not configured on this instance')
		expect(wrapper.find('a[href$="/self-hosting/single-sign-on"]').text()).toContain('View setup guide')
		expect(wrapper.find('[data-testid="sso-summary"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="sso-redirect-uri"]').exists()).toBe(false)

		await wrapper.find('[data-testid="sso-details-toggle"]').trigger('click')
		await vi.waitFor(() => expect(wrapper.find<HTMLInputElement>('[data-testid="sso-redirect-uri"]').element.value).toBe(callbackUrl))
	})

	it('summarizes the provider read-only when it is on', async () => {
		const wrapper = await mountSuspended(SsoOverview, { props: { config: { enabled: true, callbackUrl, displayName: 'Pocket ID', issuer: 'https://id.example.com' } } })
		const summary = wrapper.find('[data-testid="sso-summary"]').text()
		expect(wrapper.find('[data-testid="sso-status"]').text()).toBe('Enabled')
		expect(summary).toContain('Pocket ID')
		expect(summary).toContain('https://id.example.com')
		expect(wrapper.find<HTMLInputElement>('[data-testid="sso-redirect-uri"]').element.value).toBe(callbackUrl)
		expect(wrapper.text()).toContain('Configuration changes require a restart')
		expect(wrapper.find('input[type="checkbox"], [role="switch"]').exists()).toBe(false)
	})
})
