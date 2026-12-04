import { afterEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

const cleanups: (() => void)[] = []
let keys = 0

async function setup<T>(fetch: () => Promise<T>, initial: T, key = `cache-${++keys}`) {
	const { result, unmount } = await withSetup(() => useSharedCache(key, fetch, () => initial))
	cleanups.push(unmount)
	return result
}

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useSharedCache', () => {
	it('loads once for every component that ensures it', async () => {
		const response = deferred<string[]>()
		const fetch = vi.fn(() => response.promise)
		const key = `cache-${++keys}`
		const a = await setup(fetch, [] as string[], key)
		const b = await setup(fetch, [] as string[], key)

		const first = a.ensure()
		const second = b.ensure()
		response.resolve(['x'])
		await Promise.all([first, second])
		await a.ensure()

		expect(fetch).toHaveBeenCalledTimes(1)
		expect(b.value.value).toEqual(['x'])
		expect(b.loaded.value).toBe(true)
	})

	it('keeps the newest refresh when an older one answers last', async () => {
		const older = deferred<string>()
		const newer = deferred<string>()
		const fetch = vi.fn().mockReturnValueOnce(older.promise).mockReturnValueOnce(newer.promise)
		const cache = await setup(fetch, '')

		const first = cache.refresh()
		const second = cache.refresh()
		newer.resolve('new')
		await second
		older.resolve('old')
		await first

		expect(cache.value.value).toBe('new')
	})

	it('resolves an older refresh only once the newest has landed', async () => {
		const older = deferred<string>()
		const newer = deferred<string>()
		const fetch = vi.fn().mockReturnValueOnce(older.promise).mockReturnValueOnce(newer.promise)
		const cache = await setup(fetch, '')

		let settled = false
		const first = cache.refresh().then(() => { settled = true })
		const second = cache.refresh()
		older.resolve('old')
		await new Promise(r => setTimeout(r))
		expect(settled).toBe(false)

		newer.resolve('new')
		await Promise.all([first, second])
		expect(cache.value.value).toBe('new')
	})

	it('ignores an older failure once a newer refresh has started', async () => {
		const older = deferred<string>()
		const newer = deferred<string>()
		const fetch = vi.fn().mockReturnValueOnce(older.promise).mockReturnValueOnce(newer.promise)
		const cache = await setup(fetch, '')

		const first = cache.refresh()
		const second = cache.refresh()
		older.reject(new Error('old failed'))
		newer.resolve('new')

		await expect(first).resolves.toBeUndefined()
		await second
		expect(cache.value.value).toBe('new')
	})

	it('keeps the last value when the newest refresh fails', async () => {
		const fetch = vi.fn().mockResolvedValueOnce('one').mockRejectedValueOnce(new Error('down'))
		const cache = await setup(fetch, '')

		await cache.refresh()
		await expect(cache.refresh()).rejects.toThrow('down')

		expect(cache.value.value).toBe('one')
		expect(cache.loaded.value).toBe(true)
	})

	it('tries again on ensure after a failed first load', async () => {
		const fetch = vi.fn().mockRejectedValueOnce(new Error('down')).mockResolvedValueOnce('ok')
		const cache = await setup(fetch, '')

		await expect(cache.ensure()).rejects.toThrow('down')
		expect(cache.loaded.value).toBe(false)
		await cache.ensure()

		expect(fetch).toHaveBeenCalledTimes(2)
		expect(cache.value.value).toBe('ok')
	})

	it('refreshes after ensure while the first load is in flight', async () => {
		const first = deferred<string>()
		const fetch = vi.fn().mockReturnValueOnce(first.promise).mockResolvedValueOnce('fresh')
		const cache = await setup(fetch, '')

		const ensured = cache.ensure()
		await cache.refresh()
		first.resolve('stale')
		await ensured

		expect(fetch).toHaveBeenCalledTimes(2)
		expect(cache.value.value).toBe('fresh')
	})
})

describe('shared caches', () => {
	it('fetch tags once for components mounted together', async () => {
		clearNuxtState(['tags', 'tags-loaded', 'tags-run'])
		const listTags = vi.mocked(Api.listTags)
		listTags.mockReset()
		const response = deferred<{ data: { items: Tag[] } }>()
		listTags.mockReturnValue(response.promise as never)

		const a = await withSetup(() => useTags())
		const b = await withSetup(() => useTags())
		cleanups.push(a.unmount, b.unmount)
		const loads = [a.result.ensure(), b.result.ensure()]
		response.resolve({ data: { items: [{ id: 't1', name: 'One' } as Tag] } })
		await Promise.all(loads)

		expect(listTags).toHaveBeenCalledTimes(1)
		expect(b.result.byId.value.get('t1')?.name).toBe('One')
	})
})
