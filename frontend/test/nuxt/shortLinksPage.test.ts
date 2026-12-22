import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ShortLinksPage from '~/pages/short-links.vue'
import * as Api from '~/api/generated'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const listShortLinks = vi.mocked(Api.listShortLinks) as unknown as Mock

mockNuxtImport('useLiveEvents', () => () => ({ connected: ref(true), on: () => {}, onResync: () => {} }))

function link(code: string, patch: Partial<ShortLink> = {}): ShortLink {
	return {
		id: code, code, url: `https://example.test/l/${code}`, target: `https://example.com/${code}`, active: true, clicks: 0,
		createdAt: '2026-12-06T12:00:00Z', revokedAt: null, expiresAt: null, lastClickedAt: null, ...patch,
	}
}

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	listShortLinks.mockReset()
	vi.useRealTimers()
})

async function mount() {
	const wrapper = await mountSuspended(ShortLinksPage, { attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

const queries = () => listShortLinks.mock.calls.map(c => (c[0] as { query: { q?: string } }).query.q)

describe('short links page', () => {
	it('reloads the current search after creating a link instead of adding it to the results', async () => {
		listShortLinks.mockImplementation(async (options) => {
			const q = (options as { query: { q?: string } }).query.q
			return { data: { items: q ? [link('docs')] : [link('docs'), link('new')], nextCursor: null } }
		})
		const wrapper = await mount()
		const search = document.body.querySelector<HTMLInputElement>('input[data-testid="short-links-search"], [data-testid="short-links-search"] input')!
		search.value = 'docs'
		search.dispatchEvent(new Event('input'))
		await vi.waitFor(() => expect(queries()).toContain('docs'))
		listShortLinks.mockClear()

		wrapper.findComponent({ name: 'SharingShortLinkDialog' }).vm.$emit('created', link('new'))
		await vi.waitFor(() => expect(queries()).toEqual(['docs']))
		await vi.waitFor(() => expect([...document.body.querySelectorAll('[data-testid="short-links"] tbody tr')]).toHaveLength(1))
		await new Promise(resolve => setTimeout(resolve, 50))
		expect([...document.body.querySelectorAll('[data-testid="short-links"] tbody tr')]).toHaveLength(1)
	})

	it('names the zone and offset of an expiry in its tooltip', async () => {
		useState<Me | null>('me').value = { timeZone: 'America/Chicago' } as Me
		listShortLinks.mockResolvedValue({ data: { items: [link('docs', { expiresAt: '2099-01-05T15:30:00Z' }), link('open')], nextCursor: null } })
		await mount()
		const titles = [...document.body.querySelectorAll('[data-testid="short-links"] tbody td[title]')].map(e => e.getAttribute('title'))
		expect(titles).toEqual([expect.stringContaining('America/Chicago (UTC\u221206:00)')])
		useState<Me | null>('me').value = null
	})

	it('refreshes clicks while the page is open, even with live updates connected', async () => {
		vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
		listShortLinks.mockResolvedValue({ data: { items: [link('docs')], nextCursor: null } })
		await mount()
		listShortLinks.mockResolvedValue({ data: { items: [link('docs', { clicks: 42 })], nextCursor: null } })

		vi.advanceTimersByTime(30_000)
		await vi.waitFor(() => expect(document.body.textContent).toContain('42'))
	})
})
