import { setupWorker } from 'msw/browser'
import locale from '../../../i18n/locales/en.json?raw'
import { createStore, demoHandlers } from '../../mock'
import { listen } from '../../mock/workflows'

const startupTimeoutMs = 20_000

async function start() {
	if (!('serviceWorker' in navigator)) throw new Error('This browser has no service workers.')
	const store = await createStore(sessionStorage)
	listen(store)
	addEventListener('pagehide', () => store.save())
	const worker = setupWorker(...demoHandlers(store))
	await worker.start({ onUnhandledRequest: 'bypass', quiet: true, serviceWorker: { url: '/mockServiceWorker.js' } })
}

// Starts the in-browser API before anything else asks the server for data. If the browser can't run it, the
// visitor sees why instead of a blank page. i18n isn't loaded yet this early, so the text comes from en.json directly.
export default defineNuxtPlugin({
	name: 'avenvail-demo',
	enforce: 'pre',
	async setup() {
		try {
			await Promise.race([
				start(),
				new Promise((_, reject) => setTimeout(() => reject(new Error('The demo took too long to start.')), startupTimeoutMs)),
			])
		}
		catch (error) {
			console.error('[demo] could not start', error)
			throw createError({ statusCode: 500, statusMessage: `${JSON.parse(locale).demo.startupFailed} (${error instanceof Error ? error.message : String(error)})`, fatal: true })
		}
	},
})
