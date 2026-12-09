import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ConnectPage from '~/pages/connect.vue'
import * as Api from '~/api/generated'
import type { ConsentInfo } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getConsent = Api.getOAuthConsent as unknown as Fn
const approveConsent = Api.approveOAuthConsent as unknown as Fn

const query = 'response_type=code&client_id=avn_app_1&redirect_uri=https%3A%2F%2Fapp.example%2Fcb&scope=files%3Aread%20files%3Awrite&state=s'

function info(overrides: Partial<ConsentInfo>): ConsentInfo {
	return {
		clientId: 'avn_app_1',
		clientName: 'Example app',
		host: 'app.example',
		verified: false,
		redirectUri: 'https://app.example/cb',
		requested: ['files:read', 'files:write'],
		available: ['files:read', 'files:write', 'files:trash'],
		...overrides,
	}
}

const mounted: { unmount: () => void }[] = []
const assign = vi.fn()

afterEach(() => {
	getConsent.mockReset()
	approveConsent.mockReset()
	assign.mockReset()
	vi.unstubAllGlobals()
	mounted.splice(0).forEach(w => w.unmount())
	clearNuxtData('oauth-consent')
})

async function mountPage() {
	vi.stubGlobal('location', { ...window.location, search: `?${query}`, assign })
	const wrapper = await mountSuspended(ConnectPage, { route: `/connect?${query}` })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

describe('Connect an app', () => {
	it('warns about self-registered apps and approves with the ticked scopes', async () => {
		getConsent.mockResolvedValue({ data: info({}) })
		approveConsent.mockResolvedValue({ data: { ticket: 'tk/1' } })
		const wrapper = await mountPage()

		expect(getConsent).toHaveBeenCalledWith({ query: { request: query } })
		expect(wrapper.text()).toContain('Connect Example app to Avenvail?')
		expect(wrapper.find('[data-testid="connect-host"]').text()).toBe('app.example')
		expect(wrapper.find('[data-testid="connect-unverified"]').exists()).toBe(true)

		await wrapper.find('form').trigger('submit')
		await vi.waitFor(() => expect(approveConsent).toHaveBeenCalledWith({ body: { request: query, scopes: ['files:read', 'files:write'] } }))
		await vi.waitFor(() => expect(assign).toHaveBeenCalledWith(`/oauth/authorize?${query}&consent_ticket=tk%2F1`))
	})

	it('shows apps with a metadata document as named by their site, and denies', async () => {
		getConsent.mockResolvedValue({ data: info({ verified: true, clientId: 'https://app.example/client.json' }) })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="connect-unverified"]').exists()).toBe(false)
		expect(wrapper.text()).toContain('Name from the app\'s site')
		await wrapper.find('[data-testid="connect-deny"]').trigger('click')
		expect(assign).toHaveBeenCalledWith(`/oauth/authorize?${query}&consent=deny`)
		expect(approveConsent).not.toHaveBeenCalled()
	})

	it('explains an unknown app', async () => {
		getConsent.mockRejectedValue({ data: { code: 'oauth_client_unknown', status: 404 } })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="connect-error"]').text()).toContain('Start connecting from the app again')
	})
})
