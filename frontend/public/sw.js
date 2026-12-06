// Handles only the Web Share Target POST. Nothing else is intercepted or cached.
const shareCache = 'avenvail-share'
const sharePath = '/share-target'

self.addEventListener('install', () => self.skipWaiting())
self.addEventListener('activate', event => event.waitUntil(self.clients.claim()))

self.addEventListener('fetch', (event) => {
	const url = new URL(event.request.url)
	if (event.request.method !== 'POST' || url.origin !== self.location.origin || url.pathname !== sharePath) return
	event.respondWith(receiveShare(event.request))
})

async function receiveShare(request) {
	const cache = await caches.open(shareCache)
	for (const key of await cache.keys()) await cache.delete(key)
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
		return Response.redirect(`${sharePath}?received=1`, 303)
	}
	catch {
		return Response.redirect(`${sharePath}?error=1`, 303)
	}
}
