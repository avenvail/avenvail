import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

const toast = vi.hoisted(() => ({ add: vi.fn() }))
mockNuxtImport('useToast', () => () => toast)

const listDuplicates = vi.mocked(Api.listDuplicates) as unknown as ReturnType<typeof vi.fn<(options: { query: { cursor?: string } }) => Promise<unknown>>>
const bulkFiles = vi.mocked(Api.bulkFiles) as unknown as ReturnType<typeof vi.fn<(options: { body: { action: string, ids: string[] } }) => Promise<unknown>>>

function group(sha256: string, ids: string[]): Api.DuplicateGroup {
	return { sha256, size: 10, count: ids.length, wasted: 10 * (ids.length - 1), files: ids.map(id => ({ id, name: `${id}.png`, folderId: null, createdAt: '2026-12-05T00:00:00Z' })) }
}

const cleanups: (() => void)[] = []

beforeEach(() => {
	toast.add.mockReset()
	listDuplicates.mockReset()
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
			.mockResolvedValueOnce({ data: { items: [group('a', ['a1', 'a2'])], nextCursor: '25', total: 2, totalWasted: 30 } })
			.mockResolvedValueOnce({ data: { items: [group('b', ['b1', 'b2', 'b3'])], nextCursor: null, total: null, totalWasted: null } })
		const d = await setup()
		await d.load()
		await d.loadMore()
		expect(d.items.value.map(g => g.sha256)).toEqual(['a', 'b'])
		expect(d.total.value).toBe(2)
		expect(d.totalWasted.value).toBe(30)
		expect(listDuplicates.mock.calls[1]![0].query.cursor).toBe('25')
	})

	it('trashes every copy but the oldest, then reloads', async () => {
		const g = group('a', ['a1', 'a2', 'a3'])
		listDuplicates.mockResolvedValue({ data: { items: [g], nextCursor: null, total: 1, totalWasted: 20 } })
		bulkFiles.mockResolvedValue({ data: { items: [], succeeded: 2, failed: 0, trashed: true, tag: null } })
		const d = await setup()
		await d.load()
		await d.trash(g)
		expect(bulkFiles).toHaveBeenCalledWith({ body: { action: 'trash', ids: ['a2', 'a3'] } })
		expect(listDuplicates).toHaveBeenCalledTimes(2)
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'success' }))
		expect(d.busy.value).toBeNull()
	})

	it('trashes only the chosen copy and reports a failure', async () => {
		const g = group('a', ['a1', 'a2'])
		bulkFiles.mockRejectedValue(new Error('offline'))
		const d = await setup()
		await d.trash(g, ['a1'])
		expect(bulkFiles).toHaveBeenCalledWith({ body: { action: 'trash', ids: ['a1'] } })
		expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({ color: 'error' }))
		expect(listDuplicates).not.toHaveBeenCalled()
	})
})
