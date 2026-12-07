import 'fake-indexeddb/auto'
import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest'
import { abandonedAfterMs, clearBlobs, currentSession, getBlob, heartbeat, pruneAbandoned, putBlob, startBlobSession } from '../../../demo/mock/blobs'

/** sessionStorage of one tab. */
function tabStorage(): Storage {
	const items = new Map<string, string>()
	return {
		getItem: (k: string) => items.get(k) ?? null,
		setItem: (k: string, v: string) => { items.set(k, v) },
		removeItem: (k: string) => { items.delete(k) },
	} as unknown as Storage
}

/** Web Locks as several tabs share them: a lock stays held until its tab "closes". */
const held = new Set<string>()
const locks = {
	request: (name: string, _options: unknown, callback: (lock: { name: string } | null) => unknown) => {
		if (held.has(name)) return Promise.resolve(callback(null))
		held.add(name)
		callback({ name })
		return new Promise(() => {})
	},
	query: async () => ({ held: [...held].map(name => ({ name })) }),
}

describe('demo upload storage', () => {
	beforeAll(() => {
		vi.stubGlobal('navigator', { ...navigator, locks })
		vi.spyOn(globalThis, 'setInterval').mockReturnValue(0 as unknown as ReturnType<typeof setInterval>)
	})
	afterAll(() => vi.unstubAllGlobals())

	it('keeps each tab\'s uploads to itself, and resets only its own', async () => {
		const a = tabStorage()
		const b = tabStorage()
		await startBlobSession(a, () => [])
		await putBlob('one', new Blob(['from a']))
		const sessionA = currentSession()

		await startBlobSession(b, () => [])
		expect(currentSession()).not.toBe(sessionA)
		expect(await getBlob('one')).toBeNull()
		await putBlob('two', new Blob(['from b']))
		await clearBlobs()
		expect(await getBlob('two')).toBeNull()

		held.delete(`avenvail-demo-session:${sessionA}`)
		await startBlobSession(a, () => ['one'])
		expect(currentSession()).toBe(sessionA)
		expect(await getBlob('one')).not.toBeNull()
	})

	it('gives a duplicated tab its own copy of the uploads it refers to', async () => {
		const original = tabStorage()
		await startBlobSession(original, () => [])
		await putBlob('photo', new Blob(['bytes']))
		const first = currentSession()

		const duplicate = tabStorage()
		duplicate.setItem('avenvail-demo-session', first)
		await startBlobSession(duplicate, () => ['photo'])
		expect(currentSession()).not.toBe(first)
		expect(await getBlob('photo')).not.toBeNull()
		await clearBlobs()

		held.delete(`avenvail-demo-session:${currentSession()}`)
		held.delete(`avenvail-demo-session:${first}`)
		await startBlobSession(original, () => ['photo'])
		expect(await getBlob('photo')).not.toBeNull()
	})

	it('deletes uploads of tabs that closed a while ago', async () => {
		const closed = tabStorage()
		await startBlobSession(closed, () => [])
		await putBlob('left', new Blob(['behind']))
		const gone = currentSession()
		held.delete(`avenvail-demo-session:${gone}`)

		await startBlobSession(tabStorage(), () => [])
		await pruneAbandoned(Date.now() + abandonedAfterMs + 1000)

		held.delete(`avenvail-demo-session:${currentSession()}`)
		await startBlobSession(closed, () => ['left'])
		expect(currentSession()).toBe(gone)
		expect(await getBlob('left')).toBeNull()
	})
})

describe('demo upload cleanup while a tab stays open', () => {
	it('deletes abandoned uploads on the open tab\'s heartbeat', async () => {
		vi.stubGlobal('navigator', { ...navigator, locks })
		const closed = tabStorage()
		await startBlobSession(closed, () => [])
		await putBlob('left', new Blob(['behind']))
		const gone = currentSession()
		held.delete(`avenvail-demo-session:${gone}`)

		const open = tabStorage()
		await startBlobSession(open, () => [])
		const stay = currentSession()
		const now = Date.now()
		vi.spyOn(Date, 'now').mockReturnValue(now + abandonedAfterMs + 1000)
		await heartbeat()
		vi.restoreAllMocks()
		held.delete(`avenvail-demo-session:${stay}`)
		await startBlobSession(closed, () => ['left'])
		expect(await getBlob('left')).toBeNull()
		vi.unstubAllGlobals()
	})
})

describe('demo upload cleanup when the browser does not say which tabs are open', () => {
	it('keeps every session rather than guess', async () => {
		vi.stubGlobal('navigator', { ...navigator, locks: { ...locks, query: () => new Promise(() => {}) } })
		vi.spyOn(globalThis, 'setInterval').mockReturnValue(0 as unknown as ReturnType<typeof setInterval>)
		const other = tabStorage()
		await startBlobSession(other, () => [])
		await putBlob('theirs', new Blob(['open tab']))
		const theirs = currentSession()

		await startBlobSession(tabStorage(), () => [])
		await pruneAbandoned(Date.now() + abandonedAfterMs + 1000)

		held.delete(`avenvail-demo-session:${currentSession()}`)
		held.delete(`avenvail-demo-session:${theirs}`)
		vi.stubGlobal('navigator', { ...navigator, locks })
		await startBlobSession(other, () => ['theirs'])
		expect(await getBlob('theirs')).not.toBeNull()
		vi.restoreAllMocks()
		vi.unstubAllGlobals()
	}, 20_000)
})
