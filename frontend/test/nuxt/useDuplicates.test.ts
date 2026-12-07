import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import * as Api from '~/api/generated'
import { duplicateGroup as group, withSetup } from './helpers'

const toast = vi.hoisted(() => ({ add: vi.fn() }))
mockNuxtImport('useToast', () => () => toast)

type Mock<A> = ReturnType<typeof vi.fn<(options: A) => Promise<unknown>>>
const listDuplicates = vi.mocked(Api.listDuplicates) as unknown as Mock<{ query: { cursor?: string, sort?: string } }>
const getDuplicateGroup = vi.mocked(Api.getDuplicateGroup) as unknown as Mock<{ path: { sha256: string } }>
const bulkFiles = vi.mocked(Api.bulkFiles) as unknown as Mock<{ body: { action: string, ids: string[] } }>

function page(items: Api.DuplicateGroup[], totals = true): { data: Api.DuplicatePage } {
	return { data: { items, nextCursor: null, ...(totals
		? { total: items.length, totalExtra: items.reduce((n, g) => n + g.count - 1, 0), totalWasted: items.reduce((n, g) => n + g.wasted, 0) }
		: { total: null, totalExtra: null, totalWasted: null }) } }
}

const ok = (succeeded: number) => ({ data: { items: [], succeeded, failed: 0, trashed: true, tag: null } })
const notFound = Object.assign(new Error('not found'), { statusCode: 404 })

const cleanups: (() => void)[] = []

beforeEach(() => {
	localStorage.clear()
	toast.add.mockReset()
	listDuplicates.mockReset()
	getDuplicateGroup.mockReset()
	bulkFiles.mockReset()
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

async function setup() {
	const { result, unmount } = await withSetup(() => useDuplicates())
	cleanups.push(unmount)
	return result
}

describe('useDuplicates', () => {
	it('keeps the totals from the first page while loading more', async () => {
		listDuplicates
			.mockResolvedValueOnce({ data: { ...page([group('a', ['a1', 'a2'])]).data, nextCursor: '25', total: 2, totalExtra: 3, totalWasted: 30 } })
			.mockResolvedValueOnce(page([group('b', ['b1', 'b2', 'b3'])], false))
		const d = await setup()
		await d.load()
		await d.loadMore()
		expect(d.items.value.map(g => g.sha256)).toEqual(['a', 'b'])
		expect(d.totals.value).toEqual({ groups: 2, extra: 3, wasted: 30 })
		expect(listDuplicates.mock.calls[1]![0].query.cursor).toBe('25')
	})

	it('sorts by recoverable space unless another sort was chosen, and reloads on a change', async () => {
		listDuplicates.mockResolvedValue(page([]))
		const d = await setup()
		await d.load()
		expect(listDuplicates.mock.calls[0]![0].query.sort).toBe('wasted')
		d.sort.value = 'name'
		await nextTick()
		expect(listDuplicates.mock.calls[1]![0].query.sort).toBe('name')
		expect(localStorage.getItem('avenvail.duplicates.sort')).toBe('name')
		expect((await setup()).sort.value).toBe('name')
	})

	it('keeps the chosen copy, trashes the rest and drops the group with its totals', async () => {
		const a = group('a', ['a1', 'a2', 'a3'])
		const b = group('b', ['b1', 'b2'], 100)
		listDuplicates.mockResolvedValue(page([b, a]))
		bulkFiles.mockResolvedValue(ok(2))
		getDuplicateGroup.mockRejectedValue(notFound)
		const d = await setup()
		await d.load()
		expect(await d.keepOnly(a, 'a2')).toBeNull()
		expect(bulkFiles).toHaveBeenCalledWith({ body: { action: 'trash', ids: ['a1', 'a3'] } })
		expect(getDuplicateGroup).toHaveBeenCalledWith({ path: { sha256: 'a' } })
		expect(d.items.value.map(g => g.sha256)).toEqual(['b'])
		expect(d.totals.value).toEqual({ groups: 1, extra: 1, wasted: 100 })
		expect(listDuplicates).toHaveBeenCalledTimes(1)
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'success' }))
		expect(d.busy.value).toBeNull()
	})

	it('updates a group that still has copies after one is trashed', async () => {
		const a = group('a', ['a1', 'a2', 'a3'])
		const after = group('a', ['a1', 'a3'])
		listDuplicates.mockResolvedValue(page([a]))
		bulkFiles.mockResolvedValue(ok(1))
		getDuplicateGroup.mockResolvedValue({ data: after })
		const d = await setup()
		await d.load()
		expect(await d.trash(a, ['a2'])).toEqual(after)
		expect(d.items.value).toEqual([after])
		expect(d.totals.value).toEqual({ groups: 1, extra: 1, wasted: 10 })
	})

	it('reports a failure and leaves the group as it was', async () => {
		const a = group('a', ['a1', 'a2'])
		bulkFiles.mockRejectedValue(new Error('offline'))
		const d = await setup()
		expect(await d.trash(a, ['a1'])).toBe(a)
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'error' }))
		expect(getDuplicateGroup).not.toHaveBeenCalled()
	})
})

describe('duplicates utils', () => {
	it('counts copies whose links or metadata trashing would affect', () => {
		const [plain, shared, tagged, both] = group('a', ['p', 's', 't', 'b']).files
		shared!.shares = 2
		tagged!.tags = [{ id: 't1', name: 'Receipts' }]
		both!.shares = 1
		both!.attachments = 1
		expect(trashWarnings([plain!, shared!, tagged!, both!])).toEqual({ shared: 2, metadata: 2 })
		expect(hasMetadata(plain!)).toBe(false)
	})

	it('adjusts the totals when a group shrinks or goes away', () => {
		const before = group('a', ['1', '2', '3', '4'])
		const totals = { groups: 3, extra: 6, wasted: 100 }
		expect(adjustTotals(totals, before, group('a', ['1', '2']))).toEqual({ groups: 3, extra: 4, wasted: 80 })
		expect(adjustTotals(totals, before, null)).toEqual({ groups: 2, extra: 3, wasted: 70 })
	})
})
