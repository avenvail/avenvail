import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, file, page, withSetup } from './helpers'

const live = vi.hoisted(() => ({ handlers: new Map<string, ((change: { fileIds?: string[] }) => void)[]>() }))

mockNuxtImport('useLiveEvents', () => () => ({
	on: (event: string, handler: (change: { fileIds?: string[] }) => void) => {
		live.handlers.set(event, [...live.handlers.get(event) ?? [], handler])
		return () => {}
	},
	onResync: () => () => {},
}))
mockNuxtImport('useFallbackPoll', () => () => {})

function emit(event: string, fileIds: string[]) {
	for (const handler of live.handlers.get(event) ?? []) handler({ fileIds })
}

type ListQuery = { id?: string[], cursor?: string, limit?: number, sort?: string, q?: string }
type ListCall = { query: ListQuery, signal?: AbortSignal }
const listFiles = vi.mocked(Api.listFiles) as unknown as ReturnType<typeof vi.fn<(options: ListCall) => Promise<unknown>>>

async function setup(view: { q?: string, sort?: string, atTop?: boolean } = {}) {
	const state = reactive({ q: view.q, sort: view.sort ?? 'newest', atTop: view.atTop ?? true })
	const { result, unmount } = await withSetup(() => useFileList({
		query: () => ({ q: state.q, sort: state.sort === 'newest' ? undefined : state.sort }),
		sort: () => state.sort,
		atTop: () => state.atTop,
	}))
	cleanups.push(unmount)
	return { list: result, state }
}

const cleanups: (() => void)[] = []

beforeEach(() => {
	live.handlers.clear()
	listFiles.mockReset()
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useFileList', () => {
	it('keeps the later view when an earlier load answers last', async () => {
		const first = deferred<unknown>()
		const second = deferred<unknown>()
		listFiles.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise)
		const { list, state } = await setup({ q: 'apple' })

		const loadingApple = list.load()
		state.q = 'banana'
		const loadingBanana = list.load()
		expect(listFiles.mock.calls[0]![0].signal!.aborted).toBe(true)

		second.resolve(page([file('banana')]))
		await loadingBanana
		first.resolve(page([file('apple'), file('apple-2')]))
		await loadingApple

		expect(list.files.value.map(f => f.id)).toEqual(['banana'])
		expect(list.total.value).toBe(1)
		expect(list.loading.value).toBe(false)
	})

	it('ignores an error from a load that a newer load replaced', async () => {
		const first = deferred<unknown>()
		listFiles.mockReturnValueOnce(first.promise).mockResolvedValueOnce(page([file('a')]))
		const { list } = await setup()

		const stale = list.load()
		await list.load()
		first.reject(new Error('aborted'))
		await stale

		expect(list.error.value).toBeNull()
		expect(list.files.value.map(f => f.id)).toEqual(['a'])
	})

	it('appends the next page without repeating files already loaded', async () => {
		listFiles
			.mockResolvedValueOnce(page([file('a'), file('b')], 'next', 3))
			.mockResolvedValueOnce(page([file('b'), file('c')], null, null))
		const { list } = await setup()
		await list.load()
		await list.loadMore()

		expect(listFiles.mock.calls[1]![0].query.cursor).toBe('next')
		expect(list.files.value.map(f => f.id)).toEqual(['a', 'b', 'c'])
		expect(list.nextCursor.value).toBeNull()
		expect(list.total.value).toBe(3)
	})

	it('drops a next page that answers after the view changed', async () => {
		const more = deferred<unknown>()
		listFiles
			.mockResolvedValueOnce(page([file('a')], 'next'))
			.mockReturnValueOnce(more.promise)
			.mockResolvedValueOnce(page([file('x')]))
		const { list } = await setup()
		await list.load()

		const loadingMore = list.loadMore()
		await list.load()
		more.resolve(page([file('old')], 'later'))
		await loadingMore

		expect(list.files.value.map(f => f.id)).toEqual(['x'])
		expect(list.nextCursor.value).toBeNull()
	})

	it('cancels a next page when the view changes, and a later next page is not cut short by it', async () => {
		const stale = deferred<unknown>()
		const fresh = deferred<unknown>()
		listFiles
			.mockResolvedValueOnce(page([file('a')], 'next'))
			.mockReturnValueOnce(stale.promise)
			.mockResolvedValueOnce(page([file('x')], 'next'))
			.mockReturnValueOnce(fresh.promise)
		const { list } = await setup()
		await list.load()

		const loadingStale = list.loadMore()
		await list.load()
		expect(listFiles.mock.calls[1]![0].signal!.aborted).toBe(true)
		expect(list.loadingMore.value).toBe(false)

		const loadingFresh = list.loadMore()
		stale.reject(new DOMException('aborted', 'AbortError'))
		await loadingStale
		expect(list.loadingMore.value).toBe(true)

		fresh.resolve(page([file('y')]))
		await loadingFresh
		expect(list.files.value.map(f => f.id)).toEqual(['x', 'y'])
		expect(list.loadingMore.value).toBe(false)
	})

	it('asks for one next page at a time', async () => {
		const more = deferred<unknown>()
		listFiles.mockResolvedValueOnce(page([file('a')], 'next')).mockReturnValueOnce(more.promise)
		const { list } = await setup()
		await list.load()

		const first = list.loadMore()
		await list.loadMore()
		more.resolve(page([file('b')]))
		await first

		expect(listFiles).toHaveBeenCalledTimes(2)
		expect(list.files.value.map(f => f.id)).toEqual(['a', 'b'])
	})

	it('looks up ids in batches of 200 with the view\'s filters', async () => {
		listFiles.mockImplementation(async ({ query }) => page((query.id ?? []).slice(0, 1).map(id => file(id))))
		const { list } = await setup({ q: 'tag:x' })
		const ids = Array.from({ length: 450 }, (_, i) => `f${i}`)
		const found = await list.lookup(ids)

		expect(listFiles.mock.calls.map(c => c[0].query.id!.length)).toEqual([200, 200, 50])
		expect(listFiles.mock.calls.every(c => c[0].query.q === 'tag:x' && c[0].query.limit === 200)).toBe(true)
		expect([...found.keys()]).toEqual(['f0', 'f200', 'f400'])
	})

	it('removes a patched file that no longer matches the view', async () => {
		listFiles.mockResolvedValueOnce(page([file('a'), file('b')])).mockResolvedValueOnce(page([]))
		const { list } = await setup({ q: 'tag:keep' })
		await list.load()

		list.patch({ ...file('a'), name: 'renamed.txt', shares: [] } as unknown as FileDetail)
		expect(list.files.value[0]!.name).toBe('renamed.txt')
		await vi.waitFor(() => expect(list.files.value.map(f => f.id)).toEqual(['b']))
		expect(list.total.value).toBe(1)
	})

	it('ignores a reconcile that answers after the view changed', async () => {
		const check = deferred<unknown>()
		listFiles
			.mockResolvedValueOnce(page([file('a')]))
			.mockReturnValueOnce(check.promise)
			.mockResolvedValueOnce(page([file('a'), file('b')]))
		const { list } = await setup()
		await list.load()

		const reconciling = list.reconcile('a')
		await list.load()
		check.resolve(page([]))
		await reconciling

		expect(list.files.value.map(f => f.id)).toEqual(['a', 'b'])
		expect(list.total.value).toBe(2)
	})

	it('counts a removed file only when it was loaded', async () => {
		listFiles.mockResolvedValueOnce(page([file('a')], 'next', 5))
		const { list } = await setup()
		await list.load()

		list.remove('missing')
		expect(list.total.value).toBe(5)
		list.remove('a')
		expect(list.total.value).toBe(4)
		expect(list.files.value).toEqual([])
	})
})

describe('useFileList live updates', () => {
	function serve(view: { head: FileItem[], lookup: FileItem[], total?: number }) {
		listFiles.mockImplementation(async ({ query }) => {
			if (query.id) return page(view.lookup.filter(f => query.id!.includes(f.id)))
			return page(view.head, null, view.total ?? view.head.length)
		})
	}

	it('slots a new file in at the top of a newest-first list the user is looking at', async () => {
		listFiles.mockResolvedValueOnce(page([file('b', '2026-01-02T00:00:00Z'), file('a', '2026-01-01T00:00:00Z')]))
		const { list } = await setup()
		await list.load()

		const fresh = file('c', '2026-01-03T00:00:00Z')
		serve({ head: [fresh, ...list.files.value], lookup: [fresh] })
		emit('files.changed', ['c'])

		await vi.waitFor(() => expect(list.files.value.map(f => f.id)).toEqual(['c', 'b', 'a']))
		expect(list.total.value).toBe(3)
		expect(list.incoming.value).toEqual([])
	})

	it('holds a new file behind the notice when the user has scrolled away or sorted otherwise', async () => {
		listFiles.mockResolvedValueOnce(page([file('a')]))
		const { list } = await setup({ sort: 'size-asc' })
		await list.load()

		const fresh = file('tiny')
		serve({ head: [fresh, file('a')], lookup: [fresh] })
		emit('files.changed', ['tiny'])

		await vi.waitFor(() => expect(list.incoming.value).toEqual(['tiny']))
		expect(list.files.value.map(f => f.id)).toEqual(['a'])
	})

	it('replaces a changed file and drops one that left the view', async () => {
		listFiles.mockResolvedValueOnce(page([file('a'), file('b')]))
		const { list } = await setup()
		await list.load()

		serve({ head: [file('a', undefined, { name: 'renamed.txt' })], lookup: [file('a', undefined, { name: 'renamed.txt' })] })
		emit('files.changed', ['a', 'b'])

		await vi.waitFor(() => expect(list.files.value.map(f => f.name)).toEqual(['renamed.txt']))
		expect(list.total.value).toBe(1)
	})

	it('discards a live refresh that answers after the view reloaded', async () => {
		listFiles.mockResolvedValueOnce(page([file('a')]))
		const { list } = await setup()
		await list.load()

		const lookup = deferred<unknown>()
		listFiles.mockReturnValueOnce(lookup.promise)
		emit('files.changed', ['old'])
		await vi.waitFor(() => expect(listFiles).toHaveBeenCalledTimes(2))
		const refreshSignal = listFiles.mock.calls[1]![0].signal!

		listFiles.mockResolvedValueOnce(page([file('x')]))
		await list.load()
		expect(refreshSignal.aborted).toBe(true)
		listFiles.mockResolvedValueOnce(page([file('old'), file('x')]))
		lookup.resolve(page([file('old')]))
		await new Promise(resolve => setTimeout(resolve, 50))

		expect(list.files.value.map(f => f.id)).toEqual(['x'])
		expect(list.incoming.value).toEqual([])
	})

	it('moves a renamed file to its place in a name sort', async () => {
		listFiles.mockResolvedValueOnce(page(['a', 'b', 'c'].map(n => file(n, undefined, { name: `${n}.txt` }))))
		const { list } = await setup({ sort: 'name-asc' })
		await list.load()

		const renamed = file('a', undefined, { name: 'Z.txt' })
		serve({ head: [file('b', undefined, { name: 'b.txt' }), file('c', undefined, { name: 'c.txt' }), renamed], lookup: [renamed] })
		emit('files.changed', ['a'])

		await vi.waitFor(() => expect(list.files.value.map(f => f.name)).toEqual(['b.txt', 'c.txt', 'Z.txt']))
		expect(list.incoming.value).toEqual([])
	})

	it('drops a file whose new size sorts past the loaded page', async () => {
		listFiles.mockResolvedValueOnce(page([file('a', undefined, { size: 1 }), file('b', undefined, { size: 2 })], 'next', 5))
		const { list } = await setup({ sort: 'size-asc' })
		await list.load()

		const grown = file('a', undefined, { size: 100 })
		serve({ head: [file('b', undefined, { size: 2 })], lookup: [grown], total: 5 })
		emit('files.changed', ['a'])

		await vi.waitFor(() => expect(list.files.value.map(f => f.id)).toEqual(['b']))
		expect(list.incoming.value).toEqual([])
		expect(list.total.value).toBe(5)
	})
})
