import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { deferred, withSetup } from './helpers'

const toast = vi.hoisted(() => ({ notify: vi.fn() }))
mockNuxtImport('useErrorToast', () => () => toast.notify)

type Item = { id: string }
type Page = { items: Item[], nextCursor: string | null, total?: number }

function page(ids: string[], nextCursor: string | null = null, total?: number): Page {
	return { items: ids.map(id => ({ id })), nextCursor, total }
}

const cleanups: (() => void)[] = []

async function setup() {
	const fetch = vi.fn<(cursor: string | undefined, signal: AbortSignal) => Promise<Page>>()
	const onPage = vi.fn()
	const { result, unmount } = await withSetup(() => useCursorList<Item, Page>({ fetch, key: i => i.id, onPage, loadMoreError: () => 'Could not load more' }))
	cleanups.push(unmount)
	return { list: result, fetch, onPage, unmount }
}

const ids = (items: Item[]) => items.map(i => i.id)

beforeEach(() => toast.notify.mockReset())

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useCursorList', () => {
	it('loads the first page and reports it', async () => {
		const { list, fetch, onPage } = await setup()
		fetch.mockResolvedValueOnce(page(['a', 'b'], 'next', 5))

		await list.load()

		expect(fetch.mock.calls[0]![0]).toBeUndefined()
		expect(ids(list.items.value)).toEqual(['a', 'b'])
		expect(list.nextCursor.value).toBe('next')
		expect(onPage).toHaveBeenCalledWith(page(['a', 'b'], 'next', 5))
		expect(list.loading.value).toBe(false)
	})

	it('keeps the newer load when an older one answers last, and cancels the older one', async () => {
		const { list, fetch } = await setup()
		const older = deferred<Page>()
		fetch.mockReturnValueOnce(older.promise).mockResolvedValueOnce(page(['new']))

		const first = list.load()
		await list.load()
		expect(fetch.mock.calls[0]![1].aborted).toBe(true)
		older.resolve(page(['old']))
		await first

		expect(ids(list.items.value)).toEqual(['new'])
		expect(list.loading.value).toBe(false)
	})

	it('keeps a load error only for the current load', async () => {
		const { list, fetch } = await setup()
		const older = deferred<Page>()
		fetch.mockReturnValueOnce(older.promise).mockResolvedValueOnce(page(['a']))

		const first = list.load()
		await list.load()
		older.reject(new Error('aborted'))
		await first
		expect(list.error.value).toBeNull()

		fetch.mockRejectedValueOnce(new Error('offline'))
		await list.load()
		expect(list.error.value).toBeInstanceOf(Error)
	})

	it('appends the next page without repeating items and reports it', async () => {
		const { list, fetch, onPage } = await setup()
		fetch.mockResolvedValueOnce(page(['a', 'b'], 'next')).mockResolvedValueOnce(page(['b', 'c']))
		await list.load()

		await list.loadMore()

		expect(fetch.mock.calls[1]![0]).toBe('next')
		expect(ids(list.items.value)).toEqual(['a', 'b', 'c'])
		expect(list.nextCursor.value).toBeNull()
		expect(onPage).toHaveBeenCalledTimes(2)
	})

	it('asks for one next page at a time', async () => {
		const { list, fetch } = await setup()
		const more = deferred<Page>()
		fetch.mockResolvedValueOnce(page(['a'], 'next')).mockReturnValueOnce(more.promise)
		await list.load()

		const first = list.loadMore()
		await list.loadMore()
		more.resolve(page(['b']))
		await first

		expect(fetch).toHaveBeenCalledTimes(2)
		expect(ids(list.items.value)).toEqual(['a', 'b'])
	})

	it('cancels a next page when the list reloads, without an error or a stuck spinner', async () => {
		const { list, fetch, onPage } = await setup()
		const stale = deferred<Page>()
		const fresh = deferred<Page>()
		fetch
			.mockResolvedValueOnce(page(['a'], 'next'))
			.mockReturnValueOnce(stale.promise)
			.mockResolvedValueOnce(page(['x'], 'next'))
			.mockReturnValueOnce(fresh.promise)
		await list.load()

		const loadingStale = list.loadMore()
		await list.load()
		expect(fetch.mock.calls[1]![1].aborted).toBe(true)
		expect(list.loadingMore.value).toBe(false)

		const loadingFresh = list.loadMore()
		stale.reject(new DOMException('aborted', 'AbortError'))
		await loadingStale
		expect(list.loadingMore.value).toBe(true)
		expect(toast.notify).not.toHaveBeenCalled()

		fresh.resolve(page(['y']))
		await loadingFresh
		expect(ids(list.items.value)).toEqual(['x', 'y'])
		expect(onPage).toHaveBeenCalledTimes(3)
	})

	it('shows an error when the next page fails', async () => {
		const { list, fetch } = await setup()
		const error = new Error('offline')
		fetch.mockResolvedValueOnce(page(['a'], 'next')).mockRejectedValueOnce(error)
		await list.load()

		await list.loadMore()

		expect(toast.notify).toHaveBeenCalledWith('Could not load more', error)
		expect(list.loadingMore.value).toBe(false)
		expect(list.nextCursor.value).toBe('next')
	})

	it('cancels requests in flight when the page goes away', async () => {
		const { list, fetch, unmount } = await setup()
		fetch.mockReturnValueOnce(new Promise(() => {}))
		list.load()
		unmount()
		expect(fetch.mock.calls[0]![1].aborted).toBe(true)
	})
})
