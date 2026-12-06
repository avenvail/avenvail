import { afterEach, describe, expect, it } from 'vitest'

interface Entry { body: string, type?: string }

class MemoryCache {
	entries = new Map<string, Entry>()
	async match(key: string) {
		const entry = this.entries.get(key)
		if (!entry) return undefined
		return { json: async () => JSON.parse(entry.body), blob: async () => new Blob([entry.body], { type: entry.type }) }
	}
}

function storage() {
	const caches = new Map<string, MemoryCache>()
	return {
		caches,
		has: async (name: string) => caches.has(name),
		keys: async () => [...caches.keys()],
		open: async (name: string) => {
			if (!caches.has(name)) caches.set(name, new MemoryCache())
			return caches.get(name)!
		},
		delete: async (name: string) => caches.delete(name),
	} as unknown as CacheStorage & { caches: Map<string, MemoryCache> }
}

const now = Date.UTC(2026, 11, 6)
const shareId = (at: number, n: number) => `${at}-${String(n).repeat(8)}-1111-4111-8111-111111111111`
const idA = shareId(now, 1)
const idB = shareId(now, 2)

async function store(cache: CacheStorage, id: string, files: Record<string, string> = { 'a.png': 'png-bytes' }, extra = {}) {
	const c = await cache.open(sharePrefix + id) as unknown as MemoryCache
	const names = Object.keys(files)
	c.entries.set('/share-target/meta', { body: JSON.stringify({ title: '', text: '', url: '', files: names.map(name => ({ name, type: 'image/png' })), ...extra }) })
	names.forEach((name, i) => c.entries.set(`/share-target/file/${i}`, { body: files[name]!, type: 'image/png' }))
}

afterEach(() => sessionStorage.clear())

describe('readSharedItems', () => {
	it('returns null for a missing, unknown or malformed share id', async () => {
		const store = storage()
		expect(await readSharedItems(undefined, store, now)).toBeNull()
		expect(await readSharedItems(idA, store, now)).toBeNull()
		expect(await readSharedItems('../x', store, now)).toBeNull()
		expect(store.caches.size).toBe(0)
	})

	it('rebuilds the shared files with their names and types', async () => {
		const cache = storage()
		await store(cache, idA, { 'a.png': 'png-bytes', 'b.png': 'more' }, { title: 'Trip', url: 'https://example.test/' })

		const shared = (await readSharedItems(idA, cache, now))!
		expect(shared.title).toBe('Trip')
		expect(shared.url).toBe('https://example.test/')
		expect(shared.files.map(f => [f.name, f.type, f.size])).toEqual([['a.png', 'image/png', 9], ['b.png', 'image/png', 4]])
		expect(await shared.files[0]!.text()).toBe('png-bytes')
	})

	it('drops an expired share instead of showing it', async () => {
		const cache = storage()
		const old = shareId(now - shareLifetimeMs - 1, 3)
		await store(cache, old)
		expect(await readSharedItems(old, cache, now)).toBeNull()
		expect(cache.caches.has(sharePrefix + old)).toBe(false)
	})

	it('keeps two shares apart, and clearing one leaves the other', async () => {
		const cache = storage()
		await store(cache, idA, { 'first.png': 'one' })
		await store(cache, idB, { 'second.png': 'two' })
		expect((await readSharedItems(idA, cache, now))!.files.map(f => f.name)).toEqual(['first.png'])
		await clearSharedItems(idA, cache)
		expect(await readSharedItems(idA, cache, now)).toBeNull()
		expect((await readSharedItems(idB, cache, now))!.files.map(f => f.name)).toEqual(['second.png'])
	})
})

describe('a share still being written', () => {
	it('is neither shown nor removed until it expires', async () => {
		const cache = storage()
		await cache.open(sharePrefix + idA)
		expect(await readSharedItems(idA, cache, now)).toBeNull()
		await clearAllSharedItems(cache, { expiredOnly: true, now })
		expect(cache.caches.has(sharePrefix + idA)).toBe(true)

		const later = now + shareLifetimeMs
		await clearAllSharedItems(cache, { expiredOnly: true, now: later })
		expect(cache.caches.has(sharePrefix + idA)).toBe(false)
	})
})

describe('clearAllSharedItems', () => {
	it('removes every share on sign-out, and only expired ones otherwise', async () => {
		const cache = storage()
		const old = shareId(now - shareLifetimeMs - 1, 3)
		await store(cache, old)
		await store(cache, idB)
		await cache.open('other-cache')
		await clearAllSharedItems(cache, { expiredOnly: true, now })
		expect([...cache.caches.keys()].sort()).toEqual([sharePrefix + idB, 'other-cache'])
		await clearAllSharedItems(cache)
		expect([...cache.caches.keys()]).toEqual(['other-cache'])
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

	it('remembers which share arrived while signed out until it is consumed', () => {
		expect(consumeSharePending()).toBeNull()
		markSharePending({ id: idA })
		expect(consumeSharePending()).toBe(`/share-target?id=${idA}`)
		expect(consumeSharePending()).toBeNull()
	})

	it('keeps a failed share\'s error through sign-in, and ignores a malformed id', () => {
		markSharePending({ error: '1' })
		expect(consumeSharePending()).toBe('/share-target?error=1')
		markSharePending({ id: 'javascript:alert(1)' })
		expect(consumeSharePending()).toBe('/share-target')
	})
})
