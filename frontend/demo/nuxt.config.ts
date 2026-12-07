import { copyFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { defineNuxtConfig } from 'nuxt/config'

// The public demo: the real dashboard with the API answered in the browser (see README.md).
export default defineNuxtConfig({
	// Cloudflare's build environment would otherwise pick its Workers preset, which writes no index.html.
	nitro: { preset: 'static' },
	hooks: {
		// The service worker must match the installed msw version, so it's copied in rather than committed.
		'build:before'() {
			const worker = createRequire(import.meta.url).resolve('msw/mockServiceWorker.js')
			copyFileSync(worker, fileURLToPath(new URL('./public/mockServiceWorker.js', import.meta.url)))
		},
	},
})
