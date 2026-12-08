import { defineConfig } from '@playwright/test'

export default defineConfig({
	testDir: './e2e',
	timeout: 60_000,
	// Keep under the 8-stream-per-user live-update limit (tests can open 2 tabs under the shared admin session).
	workers: 3,
	retries: process.env.CI ? 1 : 0,
	reporter: process.env.CI ? [['list'], ['html', { open: 'never' }]] : 'list',
	use: {
		baseURL: process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080',
		trace: 'off',
		permissions: ['clipboard-read', 'clipboard-write'],
	},
	projects: [
		{ name: 'unit', testMatch: /\.unit\.ts$/ },
		{ name: 'setup', testMatch: /auth\.setup\.ts/ },
		{
			name: 'e2e',
			testIgnore: /\.unit\.ts$/,
			dependencies: ['setup'],
			use: { storageState: '.auth/admin.json' },
		},
	],
})
