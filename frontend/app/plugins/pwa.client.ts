export default defineNuxtPlugin(() => {
	if (import.meta.dev || !('serviceWorker' in navigator)) return
	navigator.serviceWorker.register('/sw.js', { scope: '/' }).catch(() => {})
})
