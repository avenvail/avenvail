import type { Page } from '@playwright/test'
import { expect, test } from './base'

async function injectInlineScript(page: Page) {
	await page.evaluate(() => {
		const script = document.createElement('script')
		script.textContent = 'window.__injected = true'
		document.body.append(script)
	})
	expect(await page.evaluate(() => (window as { __injected?: boolean }).__injected)).toBeUndefined()
}

test('the dashboard runs under a hash-based Content-Security-Policy', async ({ page, cspViolations }) => {
	const response = await page.goto('/')
	const headers = response!.headers()
	expect(headers['content-security-policy']).toContain('frame-ancestors \'none\'')
	expect(headers['cross-origin-opener-policy']).toBe('same-origin')
	expect(headers['permissions-policy']).toContain('camera=()')

	const meta = await page.locator('meta[http-equiv="Content-Security-Policy"]').getAttribute('content')
	expect(meta).toContain('script-src \'self\' \'sha256-')
	expect(meta).toContain('connect-src \'self\'')
	expect(meta).not.toContain('\'unsafe-eval\'')
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()

	await injectInlineScript(page)
	await expect.poll(() => cspViolations.length).toBe(1)
	cspViolations.length = 0
})

test('the guard also hears violations in contexts a test opens itself', async ({ browser, cspViolations }) => {
	const guest = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const page = await guest.newPage()
	await page.goto('/login')
	await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible()
	await injectInlineScript(page)
	await expect.poll(() => cspViolations.length).toBe(1)
	cspViolations.length = 0
	await guest.close()
})
