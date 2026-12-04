import { defineVitestConfig } from '@nuxt/test-utils/config'

export default defineVitestConfig({
	test: {
		include: ['test/nuxt/**/*.test.ts'],
		setupFiles: ['test/nuxt/setup.ts'],
		hookTimeout: 60000,
		environment: 'nuxt',
		environmentOptions: { nuxt: { domEnvironment: 'happy-dom' } },
	},
})
