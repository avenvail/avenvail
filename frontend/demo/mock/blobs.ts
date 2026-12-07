// Uploaded bytes live in IndexedDB under the tab's demo session, so a reload keeps them and other tabs never see them.
// Each open tab holds a Web Lock on its session. Every open demo tab deletes, each minute, the sessions no tab holds
// that have been quiet for 10 minutes, so cleanup needs some demo tab to be open.

const memory = new Map<string, Blob>()
const dbName = 'avenvail-demo'
const sessionKey = 'avenvail-demo-session'
const lockPrefix = 'avenvail-demo-session:'
const heartbeatMs = 60_000
export const abandonedAfterMs = 10 * 60_000

let session = 'default'

export const storageTimeoutMs = 3000
let database: Promise<IDBDatabase | null> | null = null
let memoryOnly = false

/**
 * Settles with `fallback` if the browser never answers, which some mobile browsers do for IndexedDB and Web Locks.
 * `onTimeout` runs only when it gave up.
 */
function within<T>(promise: Promise<T>, fallback: T, onTimeout?: () => void): Promise<T> {
	return new Promise((resolve) => {
		const timer = setTimeout(() => {
			onTimeout?.()
			resolve(fallback)
		}, storageTimeoutMs)
		promise.then(resolve, () => resolve(fallback)).finally(() => clearTimeout(timer))
	})
}

/** True once IndexedDB failed to answer: from then on uploads live only in memory, so the two can't disagree. */
export function storageIsMemoryOnly() {
	return memoryOnly
}

/** Stops using IndexedDB for the rest of the visit. A late connection or transaction is closed or aborted. */
function switchToMemory() {
	if (memoryOnly) return
	memoryOnly = true
	const pending = database
	database = Promise.resolve(null)
	void pending?.then(db => db?.close())
}

function connect(): Promise<IDBDatabase | null> {
	if (typeof indexedDB === 'undefined') return Promise.resolve(null)
	return new Promise((resolve) => {
		const request = indexedDB.open(dbName, 2)
		request.onupgradeneeded = () => {
			const db = request.result
			if (db.objectStoreNames.contains('blobs')) db.deleteObjectStore('blobs')
			db.createObjectStore('blobs')
			db.createObjectStore('sessions')
		}
		request.onsuccess = () => {
			const db = request.result
			if (memoryOnly) {
				db.close()
				resolve(null)
				return
			}
			db.onversionchange = () => {
				db.close()
				database = null
			}
			resolve(db)
		}
		request.onerror = () => resolve(null)
		request.onblocked = () => resolve(null)
	})
}

/** One connection per tab. Without IndexedDB, uploads stay in memory and a reload drops them. */
function open(): Promise<IDBDatabase | null> {
	if (memoryOnly) return Promise.resolve(null)
	database ??= within(connect().catch(() => null), null, switchToMemory)
	return database
}

async function run<T>(name: 'blobs' | 'sessions', mode: IDBTransactionMode, action: (store: IDBObjectStore) => IDBRequest<T>): Promise<T | null> {
	const db = await open()
	if (!db || memoryOnly) return null
	let transaction: IDBTransaction | null = null
	return within(new Promise<T | null>((resolve) => {
		const tx = db.transaction(name, mode)
		transaction = tx
		const request = action(tx.objectStore(name))
		// A write counts only once its transaction commits.
		tx.oncomplete = () => resolve(request.result)
		tx.onerror = () => resolve(null)
		tx.onabort = () => resolve(null)
	}), null, () => {
		try {
			transaction?.abort()
		}
		catch {}
		switchToMemory()
	})
}

const key = (id: string, owner = session) => `${owner}/${id}`
const range = (owner: string) => IDBKeyRange.bound(`${owner}/`, `${owner}/￿`)

async function touchSession() {
	await run('sessions', 'readwrite', store => store.put(Date.now(), session))
}

/** Takes this tab's Web Lock on a session: held, taken by another open tab, or unknown when the browser didn't answer. */
async function holdLock(id: string): Promise<'held' | 'taken' | 'unknown'> {
	const locks = typeof navigator === 'undefined' ? undefined : navigator.locks
	if (!locks) return 'held'
	return within(new Promise<'held' | 'taken' | 'unknown'>((resolve) => {
		locks.request(lockPrefix + id, { ifAvailable: true }, (lock) => {
			resolve(lock ? 'held' : 'taken')
			return lock ? new Promise<void>(() => {}) : undefined
		}).catch(() => resolve('unknown'))
	}), 'unknown')
}

async function heldSessions(): Promise<Set<string> | null | 'unknown'> {
	const locks = typeof navigator === 'undefined' ? undefined : navigator.locks
	if (!locks) return null
	const snapshot = await within<LockManagerSnapshot | null>(locks.query(), null)
	if (!snapshot) return 'unknown'
	const held = snapshot.held ?? []
	return new Set(held.map(l => l.name ?? '').filter(n => n.startsWith(lockPrefix)).map(n => n.slice(lockPrefix.length)))
}

/** Deletes the bytes of sessions that no open tab holds and that haven't been seen for a while. */
export async function pruneAbandoned(now = Date.now()) {
	if (memoryOnly) return
	const held = await heldSessions()
	// Without knowing which tabs are open, deleting could take an open tab's uploads.
	if (held === 'unknown') return
	const sessions = await run<IDBValidKey[]>('sessions', 'readonly', store => store.getAllKeys()) ?? []
	for (const id of sessions.map(String)) {
		if (id === session || held?.has(id)) continue
		const seen = await run<number>('sessions', 'readonly', store => store.get(id))
		if (seen !== null && now - seen < abandonedAfterMs) continue
		await run('blobs', 'readwrite', store => store.delete(range(id)))
		await run('sessions', 'readwrite', store => store.delete(id))
	}
}

/**
 * Picks this tab's session: the one sessionStorage remembers, unless another open tab already holds it
 * (a duplicated tab copies sessionStorage), in which case the tab starts its own and copies the bytes it refers to.
 */
/**
 * Picks this tab's session: the one sessionStorage remembers, unless another open tab already holds it
 * (a duplicated tab copies sessionStorage), in which case the tab starts its own and copies the bytes it refers to.
 * If the browser can't confirm the lock, the tab works alone in memory so it can never touch another tab's uploads.
 */
export async function startBlobSession(storage: Storage | null, refersTo: () => string[]) {
	const remembered = storage?.getItem(sessionKey)
	memory.clear()
	let lock = remembered ? await holdLock(remembered) : 'taken'
	if (lock === 'held') {
		session = remembered!
	}
	else {
		session = crypto.randomUUID()
		if (lock === 'taken') lock = await holdLock(session)
		for (const id of remembered ? refersTo() : []) {
			const blob = await run<Blob>('blobs', 'readonly', store => store.get(key(id, remembered!)))
			if (!blob) continue
			if (lock === 'unknown') memory.set(id, blob)
			else await run('blobs', 'readwrite', store => store.put(blob, key(id)))
		}
		if (lock === 'unknown') {
			switchToMemory()
			return
		}
		storage?.setItem(sessionKey, session)
	}
	await touchSession()
	await pruneAbandoned()
	if (typeof setInterval !== 'undefined') setInterval(() => void heartbeat(), heartbeatMs)
}

/** Runs every minute while the tab is open: marks this session as alive and deletes abandoned ones. */
export async function heartbeat() {
	await touchSession()
	await pruneAbandoned()
}

export function currentSession() {
	return session
}

export async function putBlob(id: string, blob: Blob) {
	memory.set(id, blob)
	await run('blobs', 'readwrite', store => store.put(blob, key(id)))
}

export async function getBlob(id: string): Promise<Blob | null> {
	const cached = memory.get(id)
	if (cached) return cached
	const stored = await run<Blob>('blobs', 'readonly', store => store.get(key(id)))
	if (stored) memory.set(id, stored)
	return stored ?? null
}

export async function deleteBlob(id: string) {
	memory.delete(id)
	await run('blobs', 'readwrite', store => store.delete(key(id)))
}

/** Removes this session's bytes that the library no longer refers to. */
export async function keepOnly(ids: Iterable<string>) {
	const keep = new Set(ids)
	for (const id of [...memory.keys()]) {
		if (!keep.has(id)) memory.delete(id)
	}
	const keys = await run<IDBValidKey[]>('blobs', 'readonly', store => store.getAllKeys(range(session))) ?? []
	for (const stored of keys.map(String)) {
		if (!keep.has(stored.slice(session.length + 1))) await run('blobs', 'readwrite', store => store.delete(stored))
	}
}

export async function clearBlobs() {
	await keepOnly([])
}
