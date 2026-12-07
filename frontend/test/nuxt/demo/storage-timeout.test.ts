import { afterEach, describe, expect, it, vi } from 'vitest'

describe('demo storage in a browser that never answers', () => {
	afterEach(() => {
		vi.useRealTimers()
		vi.unstubAllGlobals()
	})

	it('falls back to memory instead of hanging the demo', async () => {
		vi.useFakeTimers()
		vi.stubGlobal('indexedDB', { open: () => ({}) })
		vi.stubGlobal('navigator', { ...navigator, locks: { request: () => new Promise(() => {}), query: () => new Promise(() => {}) } })
		const blobs = await import('../../../demo/mock/blobs')
		const storage = { getItem: () => null, setItem: () => {}, removeItem: () => {} } as unknown as Storage
		const started = blobs.startBlobSession(storage, () => [])
		await vi.advanceTimersByTimeAsync(blobs.storageTimeoutMs * 5)
		await started
		expect(blobs.storageIsMemoryOnly()).toBe(true)
		await blobs.putBlob('kept', new Blob(['in memory']))
		expect(await blobs.getBlob('kept')).not.toBeNull()
	})
})
