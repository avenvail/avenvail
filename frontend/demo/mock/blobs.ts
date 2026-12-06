// Files the visitor uploads stay in this tab: in memory, and in IndexedDB so a reload keeps them.

const memory = new Map<string, Blob>()
const dbName = 'avenvail-demo'

function open(): Promise<IDBDatabase | null> {
	if (typeof indexedDB === 'undefined') return Promise.resolve(null)
	return new Promise((resolve) => {
		const request = indexedDB.open(dbName, 1)
		request.onupgradeneeded = () => request.result.createObjectStore('blobs')
		request.onsuccess = () => resolve(request.result)
		request.onerror = () => resolve(null)
	})
}

async function run<T>(mode: IDBTransactionMode, action: (store: IDBObjectStore) => IDBRequest<T>): Promise<T | null> {
	const db = await open()
	if (!db) return null
	return new Promise((resolve) => {
		const request = action(db.transaction('blobs', mode).objectStore('blobs'))
		request.onsuccess = () => resolve(request.result)
		request.onerror = () => resolve(null)
	})
}

export async function putBlob(key: string, blob: Blob) {
	memory.set(key, blob)
	await run('readwrite', store => store.put(blob, key))
}

export async function getBlob(key: string): Promise<Blob | null> {
	const cached = memory.get(key)
	if (cached) return cached
	const stored = await run<Blob>('readonly', store => store.get(key))
	if (stored) memory.set(key, stored)
	return stored ?? null
}

export async function clearBlobs() {
	memory.clear()
	await run('readwrite', store => store.clear())
}
