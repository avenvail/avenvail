export const shareCacheName = 'avenvail-share'
const sharePath = '/share-target'
const pendingKey = 'avenvail-share-pending'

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

/** Reads what the service worker stored from the last share, or null when nothing is waiting. */
export async function readSharedItems(storage: CacheStorage = caches): Promise<SharedItems | null> {
	const cache = await storage.open(shareCacheName)
	const metaResponse = await cache.match(`${sharePath}/meta`)
	if (!metaResponse) return null
	const meta = await metaResponse.json() as SharedMeta
	const files: File[] = []
	for (const [i, f] of meta.files.entries()) {
		const response = await cache.match(`${sharePath}/file/${i}`)
		if (response) files.push(new File([await response.arrayBuffer()], f.name, { type: f.type }))
	}
	return { title: meta.title, text: meta.text, url: meta.url, files }
}

export async function clearSharedItems(storage: CacheStorage = caches) {
	await storage.delete(shareCacheName)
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

/** Remembers a share that arrived while signed out, so signing in returns to it. */
export function markSharePending() {
	sessionStorage.setItem(pendingKey, '1')
}

export function consumeSharePending() {
	const pending = sessionStorage.getItem(pendingKey) === '1'
	sessionStorage.removeItem(pendingKey)
	return pending
}
