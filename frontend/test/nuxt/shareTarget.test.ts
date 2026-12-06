import { afterEach, describe, expect, it } from 'vitest'

class MemoryCache {
	entries = new Map<string, Response>()
	async match(key: string) {
		return this.entries.get(key)?.clone()
	}

	async put(key: string, response: Response) {
		this.entries.set(key, response)
	}
}

function storage() {
	const caches = new Map<string, MemoryCache>()
	return {
		caches,
		open: async (name: string) => {
			if (!caches.has(name)) caches.set(name, new MemoryCache())
			return caches.get(name)!
		},
		delete: async (name: string) => caches.delete(name),
	} as unknown as CacheStorage & { caches: Map<string, MemoryCache> }
}

afterEach(() => sessionStorage.clear())

describe('readSharedItems', () => {
	it('returns null when nothing was shared', async () => {
		expect(await readSharedItems(storage())).toBeNull()
	})

	it('rebuilds the shared files with their names and types', async () => {
		const store = storage()
		const cache = await store.open(shareCacheName)
		await cache.put('/share-target/meta', Response.json({ title: 'Trip', text: '', url: 'https://example.test/', files: [{ name: 'a.png', type: 'image/png' }, { name: 'b.pdf', type: 'application/pdf' }] }))
		await cache.put('/share-target/file/0', new Response('png-bytes'))
		await cache.put('/share-target/file/1', new Response('pdf-bytes'))

		const shared = (await readSharedItems(store))!
		expect(shared.title).toBe('Trip')
		expect(shared.url).toBe('https://example.test/')
		expect(shared.files.map(f => [f.name, f.type, f.size])).toEqual([['a.png', 'image/png', 9], ['b.pdf', 'application/pdf', 9]])
		expect(await shared.files[0]!.text()).toBe('png-bytes')

		await clearSharedItems(store)
		expect(store.caches.has(shareCacheName)).toBe(false)
	})
})

describe('sharedTextFile', () => {
	it('is null when no text or link was shared', () => {
		expect(sharedTextFile({ title: 'Only a title', text: ' ', url: '' }, 'Shared text')).toBeNull()
	})

	it('adds the link after the text unless the text already has it', async () => {
		expect(sharedText({ text: 'Look at this', url: 'https://example.test/a' })).toBe('Look at this\nhttps://example.test/a')
		expect(sharedText({ text: 'Look https://example.test/a', url: 'https://example.test/a' })).toBe('Look https://example.test/a')
		expect(sharedText({ text: '', url: 'https://example.test/a' })).toBe('https://example.test/a')
	})

	it('names the file after the title, without characters a file name cannot hold', async () => {
		const file = sharedTextFile({ title: 'Docs: a/b  "guide"', text: 'hi', url: '' }, 'Shared text')!
		expect(file.name).toBe('Docs a b guide.txt')
		expect(file.type).toBe('text/plain')
		expect(await file.text()).toBe('hi\n')
		expect(sharedTextFile({ title: '', text: 'hi', url: '' }, 'Shared text')!.name).toBe('Shared text.txt')
	})
})

describe('shared uploads hand-over', () => {
	it('gives the Files page the raw files once', () => {
		const file = new File(['x'], 'x.txt')
		handOverSharedUploads([file])
		const taken = takeSharedUploads()
		expect(taken).toHaveLength(1)
		expect(taken[0]).toBe(file)
		expect(takeSharedUploads()).toEqual([])
	})

	it('remembers a share that arrived while signed out until it is consumed', () => {
		expect(consumeSharePending()).toBe(false)
		markSharePending()
		expect(consumeSharePending()).toBe(true)
		expect(consumeSharePending()).toBe(false)
	})
})
