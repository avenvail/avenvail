export default defineNuxtPlugin(() => {
	// The demo's own service worker answers the API instead.
	if (import.meta.dev || useRuntimeConfig().public.demo || !('serviceWorker' in navigator)) return
	navigator.serviceWorker.register('/sw.js', { scope: '/' }).catch(() => {})
})
