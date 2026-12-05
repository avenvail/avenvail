import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { FilesFileShares } from '#components'
import * as Api from '~/api/generated'

const revokeShare = vi.mocked(Api.revokeShare) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>

function share(id: string, patch: Partial<Share> = {}): Share {
	return { id, url: `https://example.test/s/${id}`, active: true, revokedAt: null, expiresAt: null, hasPassword: false, maxDownloads: null, views: 0, downloads: 0, ...patch } as Share
}

function fileWith(shares: Share[]): FileDetail {
	return { id: 'f1', name: 'a.png', shares } as unknown as FileDetail
}

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	revokeShare.mockReset()
})

async function mount(file: FileDetail) {
	const wrapper = await mountSuspended(FilesFileShares, { props: { file: reactive(file) }, attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

async function revokeFromMenu(wrapper: Awaited<ReturnType<typeof mount>>) {
	await openMenu(wrapper)
	menuItem('Revoke link')!.click()
	await nextTick()
	;[...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Revoke')!.click()
}

async function openMenu(wrapper: Awaited<ReturnType<typeof mount>>) {
	await wrapper.find('button[aria-label="Link actions"]').trigger('keydown', { key: 'Enter' })
	await vi.waitFor(() => expect(document.body.querySelector('[role="menu"]')).not.toBeNull())
}

const menuItem = (label: string) => [...document.body.querySelectorAll<HTMLElement>('[role="menuitem"]')].find(i => i.textContent?.trim() === label)

const urls = () => [...document.body.querySelectorAll('[data-testid="share-list"] code')].map(c => c.textContent)

describe('FilesFileShares', () => {
	it('lists the newest link first and hides revoked links until asked', async () => {
		const wrapper = await mount(fileWith([share('old'), share('gone', { active: false, revokedAt: '2026-01-01T00:00:00Z' }), share('new')]))
		expect(urls()).toEqual(['https://example.test/s/new', 'https://example.test/s/old'])

		const toggle = wrapper.findAll('button').find(b => b.text().startsWith('Show revoked links'))!
		await toggle.trigger('click')
		expect(urls()).toEqual(['https://example.test/s/new', 'https://example.test/s/old', 'https://example.test/s/gone'])
	})

	it('titles a named link by its name and others by their kind', async () => {
		await mount(fileWith([share('plain'), share('named', { name: 'Client review', hasPassword: true })]))
		const titles = [...document.body.querySelectorAll('[data-testid="share-card"]')].map(c => c.querySelector('span.flex-1')!.textContent!.trim())
		expect(titles).toEqual(['Client review', 'Public link'])
	})

	it('shows the three newest links until asked for all of them', async () => {
		const ids = ['a', 'b', 'c', 'd', 'e']
		const wrapper = await mount(fileWith([...ids.map(id => share(id)), share('gone', { active: false, revokedAt: '2026-01-01T00:00:00Z' })]))
		expect(urls()).toEqual(['e', 'd', 'c'].map(id => `https://example.test/s/${id}`))
		expect(wrapper.find('h3').text()).toBe('Share links(5)')
		expect(wrapper.find('a[href="/shares?file=f1&state=all"]').text()).toBe('Manage all links')

		const toggle = () => wrapper.findAll('button').find(b => b.text().startsWith('Show all') || b.text() === 'Show less')!
		expect(toggle().text()).toBe('Show all 5 links')
		await toggle().trigger('click')
		expect(urls()).toEqual(['e', 'd', 'c', 'b', 'a'].map(id => `https://example.test/s/${id}`))
		expect(toggle().text()).toBe('Show less')
		await toggle().trigger('click')
		expect(urls()).toHaveLength(3)
	})

	it('keeps the list compact without extra actions for three links or fewer', async () => {
		const wrapper = await mount(fileWith([share('a'), share('b'), share('c')]))
		expect(urls()).toHaveLength(3)
		expect(wrapper.findAll('button').some(b => b.text().startsWith('Show all'))).toBe(false)
		expect(wrapper.find('a[href^="/shares"]').exists()).toBe(false)
	})

	it('shows an empty state with a create action when there are no links', async () => {
		const wrapper = await mount(fileWith([]))
		expect(document.body.querySelector('[data-testid="share-list"]')).toBeNull()
		expect(wrapper.find('[data-testid="share-empty"]').text()).toContain('Create share link')
		expect(wrapper.find('h3').text()).toBe('Share links')
	})

	it('counts links that are not revoked in the header', async () => {
		const wrapper = await mount(fileWith([share('a'), share('b'), share('gone', { active: false, revokedAt: '2026-01-01T00:00:00Z' })]))
		expect(wrapper.find('h3').text()).toBe('Share links(2)')
		expect(wrapper.find('[data-testid="share-empty"]').exists()).toBe(false)
		expect(wrapper.findAll('button').some(b => b.text() === 'New link')).toBe(true)
	})

	it('keeps copy as the only visible action and the rest in the menu', async () => {
		const wrapper = await mount(fileWith([share('s1')]))
		const card = wrapper.find('[data-testid="share-card"]')
		expect(card.findAll('button').map(b => b.attributes('aria-label'))).toEqual(['Link actions', 'Copy link'])

		await openMenu(wrapper)
		expect([...document.body.querySelectorAll('[role="menuitem"]')].map(i => i.textContent?.trim())).toEqual(['Open link', 'Link settings', 'Revoke link'])
	})

	it('labels each card by type and marks links that stopped working', async () => {
		await mount(fileWith([
			share('pw', { hasPassword: true }),
			share('old', { active: false, expiresAt: '2026-01-01T00:00:00Z' }),
			share('used', { active: false, maxDownloads: 1, downloads: 1 }),
		]))
		const cards = [...document.body.querySelectorAll<HTMLElement>('[data-testid="share-card"]')]
		const header = (c: HTMLElement) => [...c.firstElementChild!.querySelectorAll('span')].map(e => e.textContent!.trim()).filter(Boolean).join(' / ')
		expect(cards.map(header)).toEqual(['Public link / Limit reached', 'Public link / Expired', 'Password-protected link'])
		expect(cards.map(c => c.dataset.state)).toEqual(['used', 'expired', 'active'])
		expect(cards[1]!.textContent).toContain('Expired ')
	})

	it('revokes a link after confirming and reports the change', async () => {
		revokeShare.mockResolvedValue({})
		const link = share('s1')
		const wrapper = await mount(fileWith([link]))

		await revokeFromMenu(wrapper)
		await vi.waitFor(() => expect(wrapper.emitted('changed')).toHaveLength(1))

		expect(revokeShare).toHaveBeenCalledWith({ path: { id: 's1' } })
		expect(link.active).toBe(false)
		expect(link.revokedAt).toBeTruthy()
	})

	it('keeps the link active when revoking fails', async () => {
		revokeShare.mockRejectedValue(new Error('offline'))
		const link = share('s1')
		const wrapper = await mount(fileWith([link]))

		await revokeFromMenu(wrapper)
		await vi.waitFor(() => expect(revokeShare).toHaveBeenCalled())
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(link.active).toBe(true)
		expect(wrapper.emitted('changed')).toBeUndefined()
	})
})

describe('FilesFileShares protection', () => {
	it('marks password links and shows their activity', async () => {
		await mount(fileWith([share('p1', { hasPassword: true, views: 12, downloads: 3, maxDownloads: 5 })]))
		const card = document.body.querySelector('[data-testid="share-card"]')!
		expect(card.textContent).toContain('Password-protected link')
		const meta = [...card.querySelectorAll('[aria-label="Link details"] li')].map(li => li.textContent?.trim())
		expect(meta).toEqual(['Never expires', '12 views', '3 of 5 downloads'])
	})
	it('counts downloads against a limit that has not been reached', async () => {
		await mount(fileWith([share('l1', { maxDownloads: 5, downloads: 0 })]))
		expect(document.body.querySelector('[aria-label="Link details"]')!.textContent).toContain('0 of 5 downloads')
	})

	it('still revokes links that have used up their downloads', async () => {
		revokeShare.mockResolvedValue({})
		const link = share('used', { active: false, maxDownloads: 1, downloads: 1 })
		const wrapper = await mount(fileWith([link]))

		expect(wrapper.find('button[aria-label="Copy link"]').exists()).toBe(false)
		await revokeFromMenu(wrapper)
		await vi.waitFor(() => expect(revokeShare).toHaveBeenCalledWith({ path: { id: 'used' } }))
		await vi.waitFor(() => expect(link.revokedAt).toBeTruthy())
		expect(wrapper.find('button[aria-label="Link actions"]').exists()).toBe(false)
	})
})
