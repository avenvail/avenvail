import { defineConfig } from '@playwright/test'

// Smoke test of the built demo (pnpm demo:generate first).
export default defineConfig({
	testDir: './e2e',
	timeout: 60_000,
	retries: process.env.CI ? 1 : 0,
	reporter: 'list',
	use: { baseURL: 'http://127.0.0.1:4180', trace: 'off', launchOptions: { executablePath: process.env.CHROMIUM_PATH } },
	webServer: { command: 'node demo/scripts/serve.mjs', url: 'http://127.0.0.1:4180', reuseExistingServer: !process.env.CI, cwd: '..' },
})
