import 'fake-indexeddb/auto'
import { afterAll, describe, expect, it, vi } from 'vitest'

describe('demo uploads when the browser does not confirm the tab\'s lock', () => {
	afterAll(() => {
		vi.unstubAllGlobals()
		vi.restoreAllMocks()
	})

	it('works alone in memory and leaves the remembered session untouched', async () => {
		vi.spyOn(globalThis, 'setInterval').mockReturnValue(0 as unknown as ReturnType<typeof setInterval>)
		const items = new Map<string, string>()
		const storage = { getItem: (k: string) => items.get(k) ?? null, setItem: (k: string, v: string) => { items.set(k, v) }, removeItem: () => {} } as unknown as Storage
		const blobs = await import('../../../demo/mock/blobs')

		vi.stubGlobal('navigator', { ...navigator, locks: undefined })
		await blobs.startBlobSession(storage, () => [])
		await blobs.putBlob('photo', new Blob(['bytes']))
		const remembered = blobs.currentSession()

		vi.stubGlobal('navigator', { ...navigator, locks: { request: () => new Promise(() => {}), query: () => new Promise(() => {}) } })
		await blobs.startBlobSession(storage, () => ['photo'])

		expect(blobs.currentSession()).not.toBe(remembered)
		expect(blobs.storageIsMemoryOnly()).toBe(true)
		expect(items.get('avenvail-demo-session')).toBe(remembered)
		expect(await blobs.getBlob('photo')).not.toBeNull()
		await blobs.clearBlobs()
		expect(await blobs.getBlob('photo')).toBeNull()
	}, 15_000)
})
