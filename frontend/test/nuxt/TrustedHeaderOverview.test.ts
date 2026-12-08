import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it, vi } from 'vitest'
import TrustedHeaderOverview from '~/components/settings/TrustedHeaderOverview.vue'
import type * as Api from '~/api/generated'

const off: Api.ProxyConfiguration = {
	enabled: false,
	fromTrustedProxy: false,
	peerAddress: '172.20.0.10',
	headerUser: null,
	userHeader: 'Remote-User',
	groupsHeader: null,
	trustedProxies: [],
	autoCreateUsers: false,
	allowedGroups: [],
	adminGroups: [],
	logoutUrl: null,
	disablePasswordLogin: false,
}

describe('proxy sign-in overview', () => {
	it('explains how to turn it on and offers the address requests come from', async () => {
		const wrapper = await mountSuspended(TrustedHeaderOverview, { props: { config: off } })
		expect(wrapper.find('[data-testid="proxy-status"]').text()).toBe('Disabled')
		expect(wrapper.text()).toContain('Proxy sign-in is not configured on this instance')
		expect(wrapper.find('a[href$="/self-hosting/proxy-sign-in"]').text()).toContain('View setup guide')
		expect(wrapper.find('[data-testid="proxy-summary"]').exists()).toBe(false)

		await wrapper.find('[data-testid="proxy-details-toggle"]').trigger('click')
		await vi.waitFor(() => expect(wrapper.find<HTMLInputElement>('[data-testid="proxy-peer-address"]').element.value).toBe('172.20.0.10'))
	})

	it('summarizes the settings read-only and says whether this page came through the proxy', async () => {
		const on: Api.ProxyConfiguration = {
			...off,
			enabled: true,
			fromTrustedProxy: true,
			headerUser: 'alice',
			groupsHeader: 'Remote-Groups',
			trustedProxies: ['172.20.0.10', 'fd00::/8'],
			autoCreateUsers: true,
			adminGroups: ['avenvail-admins'],
			logoutUrl: 'https://auth.example.com/logout',
			disablePasswordLogin: true,
		}
		const wrapper = await mountSuspended(TrustedHeaderOverview, { props: { config: on } })
		const summary = wrapper.find('[data-testid="proxy-summary"]').text()
		expect(wrapper.find('[data-testid="proxy-status"]').text()).toBe('Enabled')
		expect(wrapper.find('[data-testid="proxy-this-request"]').text()).toContain('which sent alice')
		expect(summary).toContain('172.20.0.10, fd00::/8')
		expect(summary).toContain('Remote-Groups')
		expect(summary).toContain('avenvail-admins')
		expect(summary).toContain('https://auth.example.com/logout')
		expect(summary).toContain('Created as members on first sign-in')
		expect(summary).toContain('Turned off')
		expect(wrapper.find('input[type="checkbox"], [role="switch"]').exists()).toBe(false)

		const direct = await mountSuspended(TrustedHeaderOverview, { props: { config: { ...on, fromTrustedProxy: false, headerUser: null } } })
		expect(direct.find('[data-testid="proxy-this-request"]').text()).toContain('Didn\'t come through a trusted proxy')
	})
})
