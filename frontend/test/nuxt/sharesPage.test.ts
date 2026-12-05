import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SharesPage from '~/pages/shares.vue'
import * as Api from '~/api/generated'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const listShares = vi.mocked(Api.listShares) as unknown as Mock
const revokeShares = vi.mocked(Api.revokeShares) as unknown as Mock
const getFile = vi.mocked(Api.getFile) as unknown as Mock

function link(id: string, patch: Partial<SharedLink> = {}): SharedLink {
	return {
		id, url: `https://example.test/s/${id}`, rawUrl: `https://example.test/s/${id}/raw`, createdAt: '2026-12-01T00:00:00Z', expiresAt: null,
		revokedAt: null, active: true, hasPassword: false, maxDownloads: null, downloads: 0, views: 0, lastAccessedAt: null,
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
			link('shot'),
		], { active: 16, inactive: 3 }))
		await mount()

		const tabs = [...document.body.querySelectorAll('[role="tab"]')].map(t => t.textContent?.trim())
		expect(tabs).toEqual(['Active (16)', 'Inactive (3)', 'All'])
		const [report] = rows()
		expect(report!.textContent).toContain('Password protected')
		expect(report!.textContent).toContain('2 / 5')
		expect(report!.textContent).not.toContain('Active')
		expect(report!.textContent).not.toContain('example.test')
		expect(document.body.querySelector('[data-testid="shares-showing"]')!.textContent).toContain('2 of 16')
	})

	it('shows why an inactive link stopped working', async () => {
		await useRouter().replace({ query: { state: 'all' } })
		listShares.mockResolvedValue(page([link('gone', { active: false, revokedAt: '2026-12-02T00:00:00Z' })]))
		await mount()

		expect(rows()[0]!.textContent).toContain('Revoked')
		expect(rows()[0]!.querySelector('[role="checkbox"]')).toBeNull()
		expect(rows()[0]!.querySelector('button[aria-label^="Copy"]')).toBeNull()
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
		listShares.mockResolvedValue(page([link('a'), link('b'), link('c')]))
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
})
