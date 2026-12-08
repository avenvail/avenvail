import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AssistantsPage from '~/pages/settings/assistants.vue'
import * as Api from '~/api/generated'
import type { AssistantStatus, AssistantTokenItem } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getStatus = Api.getAssistantStatus as unknown as Fn
const setStatus = Api.setAssistantStatus as unknown as Fn
const listTokens = Api.listAssistantTokens as unknown as Fn
const revokeToken = Api.revokeAssistantToken as unknown as Fn

function status(overrides: Partial<AssistantStatus>): AssistantStatus {
	return { enabled: false, endpointUrl: 'https://files.example.com/mcp', canChange: false, scopes: ['files:read'], ...overrides }
}

function token(overrides: Partial<AssistantTokenItem>): AssistantTokenItem {
	return { id: 't1', name: 'Claude Code', identifier: 'avn_mcp_abcdefgh', scopes: ['files:read'], createdAt: '2026-12-08T10:00:00Z', expiresAt: null, lastUsedAt: null, revokedAt: null, clientId: null, ...overrides }
}

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	getStatus.mockReset()
	setStatus.mockReset()
	listTokens.mockReset()
	revokeToken.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	clearNuxtData('assistant-status')
	clearNuxtData('assistant-tokens')
})

async function mountPage() {
	const wrapper = await mountSuspended(AssistantsPage)
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

describe('AI assistants settings', () => {
	it('tells members it is off and offers nothing to create', async () => {
		getStatus.mockResolvedValue({ data: status({}) })
		listTokens.mockResolvedValue({ data: [] })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="assistants-off"]').text()).toContain('Off on this instance')
		expect(wrapper.find('[data-testid="assistants-instance"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="assistant-token-new"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="assistants-endpoint"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="assistant-tokens"]').exists()).toBe(false)
	})

	it('still lists and revokes tokens while it is off', async () => {
		getStatus.mockResolvedValue({ data: status({}) })
		listTokens.mockResolvedValue({ data: [token({})] })
		revokeToken.mockResolvedValue({ data: undefined })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="assistant-token-new"]').exists()).toBe(false)
		const list = wrapper.find('[data-testid="assistant-tokens"]')
		expect(list.text()).toContain('Claude Code')
		await list.find('button').trigger('click')
		await flushPromises()
		const confirm = [...document.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Revoke' && !list.element.contains(b))
		confirm!.click()
		await vi.waitFor(() => expect(revokeToken).toHaveBeenCalledWith({ path: { id: 't1' } }))
	})

	it('lets an administrator turn it on, then shows the URL and tokens', async () => {
		getStatus.mockResolvedValue({ data: status({ canChange: true }) })
		setStatus.mockResolvedValue({ data: status({ canChange: true, enabled: true }) })
		listTokens.mockResolvedValue({ data: [token({})] })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="assistants-instance"]').text()).toContain('doesn\'t contact an AI service')
		await wrapper.find('[data-testid="assistants-enabled"]').trigger('click')

		await vi.waitFor(() => expect(setStatus).toHaveBeenCalledWith({ body: { enabled: true } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="assistant-tokens"]').text()).toContain('Claude Code'))
		expect(wrapper.find('[data-testid="assistant-tokens"]').text()).toContain('Read your library')
		expect((wrapper.find('[data-testid="assistants-endpoint"]').element as HTMLInputElement).value).toBe('https://files.example.com/mcp')
	})

	it('lists connected apps apart from tokens and disconnects them', async () => {
		getStatus.mockResolvedValue({ data: status({ enabled: true }) })
		listTokens.mockResolvedValue({ data: [
			token({}),
			token({ id: 'a1', name: 'Claude', identifier: 'claude.ai', clientId: 'https://claude.ai/oauth/client.json' }),
		] })
		revokeToken.mockResolvedValue({ data: undefined })
		const wrapper = await mountPage()

		const apps = wrapper.find('[data-testid="assistant-apps"]')
		expect(apps.text()).toContain('Claude')
		expect(apps.text()).toContain('claude.ai')
		expect(apps.text()).not.toContain('Claude Code')
		expect(wrapper.find('[data-testid="assistant-tokens"]').text()).toContain('Claude Code')

		await apps.find('button').trigger('click')
		await flushPromises()
		expect(document.body.textContent).toContain('Disconnect app?')
		const confirm = [...document.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Disconnect' && !apps.element.contains(b))
		confirm!.click()
		await vi.waitFor(() => expect(revokeToken).toHaveBeenCalledWith({ path: { id: 'a1' } }))
	})

	it('says when no app is connected yet', async () => {
		getStatus.mockResolvedValue({ data: status({ enabled: true }) })
		listTokens.mockResolvedValue({ data: [] })
		const wrapper = await mountPage()

		expect(wrapper.find('[data-testid="assistant-apps-empty"]').text()).toBe('No connected apps.')
	})
})
