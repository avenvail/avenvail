// Handles only the Web Share Target POST. Nothing else is intercepted or cached.
const sharePrefix = 'avenvail-share-'
const sharePath = '/share-target'
const shareLifetimeMs = 24 * 60 * 60 * 1000

self.addEventListener('install', () => self.skipWaiting())
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()))

self.addEventListener('fetch', (event) => {
	const url = new URL(event.request.url)
	if (event.request.method !== 'POST' || url.origin !== self.location.origin || url.pathname !== sharePath) return
	event.respondWith(receiveShare(event.request))
})

async function pruneExpired() {
	for (const name of await caches.keys()) {
		if (!name.startsWith(sharePrefix)) continue
		const meta = await (await caches.open(name)).match(`${sharePath}/meta`)
		const at = meta ? (await meta.json()).at : 0
		if (!(Date.now() - at < shareLifetimeMs)) await caches.delete(name)
	}
}

async function receiveShare(request) {
	await pruneExpired().catch(() => {})
	const id = crypto.randomUUID()
	const cache = await caches.open(sharePrefix + id)
	try {
		const form = await request.formData()
		const files = form.getAll('files').filter(f => typeof f !== 'string' && f.size > 0)
		const meta = {
			title: form.get('title') || '',
			text: form.get('text') || '',
			url: form.get('url') || '',
			files: files.map(f => ({ name: f.name, type: f.type })),
			at: Date.now(),
		}
		await Promise.all(files.map((f, i) => cache.put(`${sharePath}/file/${i}`, new Response(f, { headers: { 'Content-Type': f.type || 'application/octet-stream' } }))))
		await cache.put(`${sharePath}/meta`, new Response(JSON.stringify(meta), { headers: { 'Content-Type': 'application/json' } }))
		return Response.redirect(`${sharePath}?id=${id}`, 303)
	}
	catch {
		await caches.delete(sharePrefix + id)
		return Response.redirect(`${sharePath}?error=1`, 303)
	}
}
