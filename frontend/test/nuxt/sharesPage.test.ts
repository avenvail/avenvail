import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SharesPage from '~/pages/shares.vue'
import * as Api from '~/api/generated'

const notifyError = vi.hoisted(() => vi.fn())
mockNuxtImport('useErrorToast', () => () => notifyError)

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const listShares = vi.mocked(Api.listShares) as unknown as Mock
const revokeShares = vi.mocked(Api.revokeShares) as unknown as Mock
const getFile = vi.mocked(Api.getFile) as unknown as Mock

function link(id: string, patch: Partial<SharedLink> = {}): SharedLink {
	return {
		id, url: `https://example.test/s/${id}`, rawUrl: `https://example.test/s/${id}/raw`, createdAt: new Date(2026, 11, 1, 12).toISOString(), expiresAt: null,
		revokedAt: null, active: true, hasPassword: false, maxDownloads: null, downloads: 0, views: 0, lastAccessedAt: null, name: null, kind: 'file',
		folder: null, fileCount: null, preview: null, empty: false, includeCaptions: false,
		file: { id: `f-${id}`, name: `${id}.png`, mimeType: 'image/png', size: 1, contentUrl: `/api/v1/files/f-${id}/content`, thumbnailUrl: null },
		...patch,
	}
}

function page(items: SharedLink[], counts = { active: items.filter(i => i.active).length, inactive: items.filter(i => !i.active).length }) {
	return { data: { items, nextCursor: null, counts } }
}

const mounted: { unmount: () => void }[] = []

afterEach(async () => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	listShares.mockReset()
	revokeShares.mockReset()
	getFile.mockReset()
	await useRouter().replace({ query: {} })
})

async function mount() {
	const wrapper = await mountSuspended(SharesPage, { attachTo: document.body, route: useRouter().currentRoute.value.fullPath })
	mounted.push(wrapper)
	return wrapper
}

const rows = () => [...document.body.querySelectorAll('[data-testid="shared-links"] tbody tr')]

describe('shared links page', () => {
	it('shows counts in the tabs and leaves out the status badge for active links', async () => {
		listShares.mockResolvedValue(page([
			link('report', { hasPassword: true, maxDownloads: 5, downloads: 2, views: 8 }),
			link('shot', { name: 'Client review' }),
		], { active: 16, inactive: 3 }))
		await mount()

		const tabs = [...document.body.querySelectorAll('[role="tab"]')].map(t => t.textContent?.trim())
		expect(tabs).toEqual(['Active (16)', 'Inactive (3)', 'All'])
		const [report] = rows()
		expect(report!.textContent).toContain('Password protected')
		expect(report!.textContent).toContain('2 / 5')
		expect(report!.textContent).not.toContain('Active')
		expect(report!.textContent).not.toContain('example.test')
		expect(report!.querySelector('[data-testid="share-identity"]')!.textContent).toContain('/s/report')
		expect(report!.textContent).toMatch(/Created (Dec 1, 2026|today|yesterday)/)
		expect(rows()[1]!.querySelector('[data-testid="share-identity"]')!.textContent).toContain('Client review')
		expect(document.body.querySelector('[data-testid="shares-showing"]')!.textContent).toContain('2 of 16')
	})

	it('names folder and multi-file links and links folders to the library', async () => {
		listShares.mockResolvedValue(page([
			link('docs', { kind: 'folder', file: null, folder: { id: 'd1', name: 'Docs' } }),
			link('set', { kind: 'files', file: null, fileCount: 3, preview: { id: 'p1', name: 'first.png', mimeType: 'image/png', size: 1, contentUrl: '/api/v1/files/p1/content', thumbnailUrl: null } }),
		]))
		await mount()

		const [docs, set] = rows()
		expect(docs!.querySelector('[data-testid="share-title"]')!.textContent).toBe('Docs')
		expect(docs!.querySelector('a[href="/?folder=d1"]')).not.toBeNull()
		expect(set!.querySelector('[data-testid="share-title"]')!.textContent).toBe('3 files')
		expect(set!.querySelector('[data-testid="share-kind"]')).not.toBeNull()
		expect(set!.querySelector('td a')).toBeNull()
		expect(set!.querySelector('button[aria-label="Copy link to 3 files"]')).not.toBeNull()
	})

	it('shows why an inactive link stopped working', async () => {
		await useRouter().replace({ query: { state: 'all' } })
		listShares.mockResolvedValue(page([link('gone', { active: false, revokedAt: '2026-12-02T00:00:00Z' })]))
		await mount()

		expect(rows()[0]!.textContent).toContain('Revoked')
		expect(rows()[0]!.querySelector('[role="checkbox"]')).toBeNull()
		expect(rows()[0]!.querySelector('button[aria-label^="Copy"]')).toBeNull()
	})

	it('marks a files link whose files have all left the library', async () => {
		await useRouter().replace({ query: { state: 'all' } })
		listShares.mockResolvedValue(page([link('empty', { active: false, empty: true, kind: 'files', file: null, fileCount: 0 })]))
		await mount()

		expect(rows()[0]!.getAttribute('data-state')).toBe('empty')
		expect(rows()[0]!.textContent).toContain('No files left')
	})

	it('sends the search and filters to the server', async () => {
		listShares.mockResolvedValue(page([]))
		await mount()
		await useRouter().replace({ query: { q: 'report', access: 'password', expiry: 'soon', sort: 'expires' } })
		await vi.waitFor(() => expect(listShares).toHaveBeenLastCalledWith(expect.objectContaining({
			query: { state: 'active', q: 'report', access: 'password', expiry: 'soon', file: undefined, sort: 'expires', cursor: undefined },
		})))
		await vi.waitFor(() => expect(document.body.textContent).toContain('No links match'))
	})

	it('revokes the selected links after confirmation and updates the counts', async () => {
		listShares.mockResolvedValueOnce(page([link('a'), link('b'), link('c')])).mockReturnValue(new Promise(() => {}))
		revokeShares.mockResolvedValue({ data: { revoked: 2 } })
		await mount()

		const check = (row: Element) => (row.querySelector('[role="checkbox"]') as HTMLElement).click()
		check(rows()[0]!)
		check(rows()[2]!)
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('2 selected'))

		;[...document.body.querySelectorAll('[data-testid="shares-selection"] button')].find(b => b.textContent?.trim() === 'Revoke')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
		await vi.waitFor(() => expect(document.body.textContent).toContain('Revoke 2 links?'))
		;(document.body.querySelector('[data-testid="bulk-revoke-confirm"]') as HTMLElement).click()

		await vi.waitFor(() => expect(rows()).toHaveLength(1))
		expect(revokeShares).toHaveBeenCalledWith({ body: { ids: ['a', 'c'] } })
		expect(rows()[0]!.textContent).toContain('b.png')
		const tabs = [...document.body.querySelectorAll('[role="tab"]')].map(t => t.textContent?.trim())
		expect(tabs).toEqual(['Active (1)', 'Inactive (2)', 'All'])
		expect(document.body.querySelector('[data-testid="shares-selection"]')).toBeNull()
	})

	it('keeps selected links that a new search still lists, and closes the revoke dialog when none are left', async () => {
		listShares
			.mockResolvedValueOnce(page([link('a'), link('b')]))
			.mockResolvedValueOnce(page([link('a')]))
			.mockResolvedValue(page([link('b')]))
		await mount()

		;(rows()[0]!.querySelector('[role="checkbox"]') as HTMLElement).click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('1 selected'))
		await useRouter().replace({ query: { q: 'a' } })
		await vi.waitFor(() => expect(rows()).toHaveLength(1))
		expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('1 selected')

		;[...document.body.querySelectorAll('[data-testid="shares-selection"] button')].find(b => b.textContent?.trim() === 'Revoke')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
		await vi.waitFor(() => expect(document.body.textContent).toContain('Revoke 1 link?'))
		await useRouter().replace({ query: { q: 'b' } })
		await vi.waitFor(() => expect(rows()[0]?.textContent).toContain('b.png'))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="bulk-revoke-confirm"]')).toBeNull())
		expect(document.body.querySelector('[data-testid="shares-selection"]')).toBeNull()
	})

	it('filters to one file from the URL with a chip that clears it', async () => {
		await useRouter().replace({ query: { file: 'f-x', state: 'all' } })
		listShares.mockResolvedValue(page([]))
		getFile.mockResolvedValue({ data: { id: 'f-x', name: 'Q4 report.pdf' } })
		await mount()

		expect(listShares).toHaveBeenLastCalledWith(expect.objectContaining({ query: expect.objectContaining({ file: 'f-x', state: 'all' }) }))
		const chip = () => document.body.querySelector('[data-testid="shares-file-filter"]') as HTMLElement | null
		await vi.waitFor(() => expect(chip()?.textContent).toContain('Q4 report.pdf'))
		chip()!.click()
		await vi.waitFor(() => expect(useRoute().query.file).toBeUndefined())
		await vi.waitFor(() => expect(chip()).toBeNull())
	})

	it('reloads after revoking every loaded link, so the links beyond them show up', async () => {
		listShares
			.mockResolvedValueOnce({ data: { items: [link('a'), link('b')], nextCursor: 'b', counts: { active: 3, inactive: 0 } } })
			.mockResolvedValue({ data: { items: [link('c')], nextCursor: null, counts: { active: 1, inactive: 2 } } })
		revokeShares.mockResolvedValue({ data: { revoked: 2 } })
		await mount()

		;(document.body.querySelector('thead [role="checkbox"]') as HTMLElement).click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('2 selected'))
		;[...document.body.querySelectorAll('[data-testid="shares-selection"] button')].find(b => b.textContent?.trim() === 'Revoke')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="bulk-revoke-confirm"]')).not.toBeNull())
		;(document.body.querySelector('[data-testid="bulk-revoke-confirm"]') as HTMLElement).click()

		await vi.waitFor(() => expect(rows().map(r => r.textContent)).toEqual([expect.stringContaining('c.png')]))
		expect(listShares).toHaveBeenCalledTimes(2)
		expect(document.body.querySelector('[data-testid="shares-showing"]')!.textContent).toContain('1 of 1')
	})

	it('revokes a large selection in batches and keeps what failed', async () => {
		const many = Array.from({ length: 501 }, (_, i) => link(`l${String(i).padStart(3, '0')}`))
		listShares.mockResolvedValueOnce(page(many)).mockReturnValue(new Promise(() => {}))
		revokeShares.mockResolvedValueOnce({ data: { revoked: 500 } }).mockRejectedValueOnce(new Error('offline'))
		await mount()

		;(document.body.querySelector('thead [role="checkbox"]') as HTMLElement).click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('501 selected'))
		;[...document.body.querySelectorAll('[data-testid="shares-selection"] button')].find(b => b.textContent?.trim() === 'Revoke')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="bulk-revoke-confirm"]')).not.toBeNull())
		;(document.body.querySelector('[data-testid="bulk-revoke-confirm"]') as HTMLElement).click()

		await vi.waitFor(() => expect(revokeShares).toHaveBeenCalledTimes(2))
		expect((revokeShares.mock.calls[0]![0] as { body: { ids: string[] } }).body.ids).toHaveLength(500)
		expect((revokeShares.mock.calls[1]![0] as { body: { ids: string[] } }).body.ids).toEqual(['l500'])
		await vi.waitFor(() => expect(rows()).toHaveLength(1))
		expect(notifyError).toHaveBeenCalledWith('Revoked 500 of 501 links. The rest weren\'t revoked.', expect.any(Error))
		expect(document.body.querySelector('[data-testid="shares-selection"]')?.textContent).toContain('1 selected')
	}, 30_000)

	it('reloads after a link\'s settings are saved, so filters and counts stay right', async () => {
		await useRouter().replace({ query: { access: 'password' } })
		listShares
			.mockResolvedValueOnce(page([link('locked', { hasPassword: true })]))
			.mockResolvedValue(page([]))
		const wrapper = await mount()

		const dialogHost = wrapper.vm as unknown as { $: { setupState: { saved: (s: Share) => void } } }
		dialogHost.$.setupState.saved({ ...link('locked'), hasPassword: false })

		await vi.waitFor(() => expect(listShares).toHaveBeenCalledTimes(2))
		await vi.waitFor(() => expect(rows()).toHaveLength(0))
	})
})
