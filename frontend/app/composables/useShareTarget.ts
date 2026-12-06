export const sharePrefix = 'avenvail-share-'
export const shareLifetimeMs = 24 * 60 * 60 * 1000
const sharePath = '/share-target'
const pendingKey = 'avenvail-share-pending'
const shareId = /^\d{13}-[0-9a-f-]{36}$/

export interface SharedItems {
	title: string
	text: string
	url: string
	files: File[]
}

interface SharedMeta {
	title: string
	text: string
	url: string
	files: { name: string, type: string }[]
}

const isShareId = (id: unknown): id is string => typeof id === 'string' && shareId.test(id)
/** Ids start with the time the share arrived, so age is known before its files and metadata are written. */
const expired = (id: string, now: number) => !(now - Number(id.split('-')[0]) < shareLifetimeMs)

/** Reads one share the service worker stored, or null when it is gone or expired. Files stay backed by Cache Storage, not memory. */
export async function readSharedItems(id: unknown, storage: CacheStorage = caches, now = Date.now()): Promise<SharedItems | null> {
	if (!isShareId(id) || !(await storage.has(sharePrefix + id))) return null
	if (expired(id, now)) {
		await storage.delete(sharePrefix + id)
		return null
	}
	const cache = await storage.open(sharePrefix + id)
	const metaResponse = await cache.match(`${sharePath}/meta`)
	if (!metaResponse) return null
	const meta = await metaResponse.json() as SharedMeta
	const files: File[] = []
	for (const [i, f] of meta.files.entries()) {
		const response = await cache.match(`${sharePath}/file/${i}`)
		if (response) files.push(new File([await response.blob()], f.name, { type: f.type }))
	}
	return { title: meta.title, text: meta.text, url: meta.url, files }
}

export async function clearSharedItems(id: unknown, storage: CacheStorage = caches) {
	if (isShareId(id)) await storage.delete(sharePrefix + id)
}

/** Drops every stored share, or only expired ones. */
export async function clearAllSharedItems(storage: CacheStorage = caches, { expiredOnly = false, now = Date.now() } = {}) {
	for (const name of await storage.keys()) {
		if (!name.startsWith(sharePrefix)) continue
		if (expiredOnly && !expired(name.slice(sharePrefix.length), now)) continue
		await storage.delete(name)
	}
}

export function sharedText(items: Pick<SharedItems, 'text' | 'url'>) {
	const text = items.text.trim()
	const url = items.url.trim()
	if (!url || text.includes(url)) return text
	return text ? `${text}\n${url}` : url
}

const unsafeName = /[\\/:*?"<>|\p{Cc}]+/gu
const spaces = /\s+/g

/** Shared text and links become a .txt file named after the shared page's title. */
export function sharedTextFile(items: Pick<SharedItems, 'title' | 'text' | 'url'>, fallbackName: string): File | null {
	const body = sharedText(items)
	if (!body) return null
	const base = items.title.replace(unsafeName, ' ').replace(spaces, ' ').trim().slice(0, 100) || fallbackName
	return new File([`${body}\n`], `${base}.txt`, { type: 'text/plain' })
}

const useSharedUploads = () => useState<File[]>('sharedUploads', () => [])

/** Hands files from the share page to the Files page's upload queue. */
export function handOverSharedUploads(files: File[]) {
	useSharedUploads().value = markRaw([...files])
}

export function takeSharedUploads(): File[] {
	const pending = useSharedUploads()
	const files = toRaw(pending.value).map(f => toRaw(f))
	pending.value = []
	return files
}

/** Remembers which share page to return to after signing in: the share's id, or its error state. */
export function markSharePending(query: Record<string, unknown>) {
	const params = new URLSearchParams()
	if (isShareId(query.id)) params.set('id', query.id)
	else if (query.error !== undefined) params.set('error', '1')
	sessionStorage.setItem(pendingKey, params.toString())
}

/** The share page to return to, or null when no share was waiting. */
export function consumeSharePending(): string | null {
	const pending = sessionStorage.getItem(pendingKey)
	sessionStorage.removeItem(pendingKey)
	if (pending === null) return null
	return pending ? `${sharePath}?${pending}` : sharePath
}
