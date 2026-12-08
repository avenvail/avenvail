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
const cleanUpDuplicates = vi.mocked(Api.cleanUpDuplicates) as unknown as Mock<{ path: { sha256: string }, body: { keep: string | null, trash: string[] } }>

function page(items: Api.DuplicateGroup[], totals = true): { data: Api.DuplicatePage } {
	return { data: { items, nextCursor: null, ...(totals
		? { total: items.length, totalExtra: items.reduce((n, g) => n + g.count - 1, 0), totalWasted: items.reduce((n, g) => n + g.wasted, 0) }
		: { total: null, totalExtra: null, totalWasted: null }) } }
}

const notFound = Object.assign(new Error('not found'), { statusCode: 404 })

const cleanups: (() => void)[] = []

beforeEach(() => {
	localStorage.clear()
	toast.add.mockReset()
	listDuplicates.mockReset()
	getDuplicateGroup.mockReset()
	cleanUpDuplicates.mockReset()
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

	it('keeps the chosen copy on the server and reloads the loaded pages', async () => {
		const a = group('a', ['a1', 'a2', 'a3'])
		const b = group('b', ['b1', 'b2'], 100)
		listDuplicates.mockResolvedValueOnce(page([b, a])).mockResolvedValueOnce(page([b]))
		cleanUpDuplicates.mockResolvedValue({ data: { trashed: 2, deleted: false, group: null } })
		const d = await setup()
		await d.load()
		expect(await d.cleanUp(a, ['a1', 'a3'], 'a2')).toBeNull()
		expect(cleanUpDuplicates).toHaveBeenCalledWith({ path: { sha256: 'a' }, body: { keep: 'a2', trash: ['a1', 'a3'], review: 'review-a' } })
		expect(listDuplicates).toHaveBeenCalledTimes(2)
		expect(d.items.value.map(g => g.sha256)).toEqual(['b'])
		expect(d.totals.value).toEqual({ groups: 1, extra: 1, wasted: 100 })
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'success', title: 'Moved 2 copies to the trash' }))
		expect(d.busy.value).toBeNull()
	})

	it('says copies were deleted when the server keeps no trash', async () => {
		const a = group('a', ['a1', 'a2', 'a3'])
		const after = group('a', ['a1', 'a3'])
		listDuplicates.mockResolvedValue(page([a]))
		cleanUpDuplicates.mockResolvedValue({ data: { trashed: 1, deleted: true, group: after } })
		const d = await setup()
		await d.load()
		expect(await d.cleanUp(a, ['a2'])).toEqual(after)
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ title: 'Deleted 1 copy' }))
	})

	it('reads the group again when it changed since it was opened', async () => {
		const a = group('a', ['a1', 'a2', 'a3'])
		const fresh = group('a', ['a1', 'a3'])
		listDuplicates.mockResolvedValue(page([a]))
		cleanUpDuplicates.mockRejectedValue(Object.assign(new Error('changed'), { statusCode: 409, data: { code: 'duplicates_changed' } }))
		getDuplicateGroup.mockResolvedValue({ data: fresh })
		const d = await setup()
		await d.load()
		expect(await d.cleanUp(a, ['a1', 'a3'], 'a2')).toEqual(fresh)
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'error' }))
		expect(listDuplicates).toHaveBeenCalledTimes(2)
	})

	it('treats a group with fewer than two copies as gone', async () => {
		getDuplicateGroup.mockRejectedValue(notFound)
		const d = await setup()
		expect(await d.readGroup('a')).toBeNull()
	})

	it('reports a failure and leaves the group as it was', async () => {
		const a = group('a', ['a1', 'a2'])
		cleanUpDuplicates.mockRejectedValue(new Error('offline'))
		const d = await setup()
		expect(await d.cleanUp(a, ['a1'])).toBe(a)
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
})
