import { setupWorker } from 'msw/browser'
import { createStore, demoHandlers } from '../../mock'
import { listen } from '../../mock/workflows'

// Starts the in-browser API before anything else asks the server for data.
export default defineNuxtPlugin({
	name: 'avenvail-demo',
	enforce: 'pre',
	async setup() {
		const store = await createStore(sessionStorage)
		listen(store)
		addEventListener('pagehide', () => store.save())
		const worker = setupWorker(...demoHandlers(store))
		await worker.start({ onUnhandledRequest: 'bypass', quiet: true, serviceWorker: { url: '/mockServiceWorker.js' } })
	},
})
