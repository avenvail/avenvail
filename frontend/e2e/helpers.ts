import { expect, type Locator, type Page } from '@playwright/test'

export const userName = 'admin'
export const password = process.env.AVENVAIL_E2E_PASSWORD ?? 'e2e correct horse battery'
const secret = process.env.AVENVAIL_E2E_SECRET ?? ''

export async function signIn(page: Page) {
	await page.goto('/')
	const setup = page.getByRole('button', { name: 'Create administrator' })
	const login = page.getByRole('button', { name: 'Sign in' })
	const upload = page.getByRole('button', { name: 'Upload' })
	await expect(setup.or(login).or(upload)).toBeVisible()
	if (await setup.isVisible()) {
		await page.getByLabel('Bootstrap secret').fill(secret)
		await page.getByLabel('User name').fill(userName)
		await page.getByLabel('Password', { exact: true }).fill(password)
		await page.getByLabel('Confirm password').fill(password)
		await page.getByRole('button', { name: 'Create administrator' }).click()
		await page.getByRole('button', { name: 'Continue' }).click()
		await page.getByRole('button', { name: 'Continue' }).click()
		await page.getByRole('button', { name: 'Skip for now' }).click()
		await page.getByRole('link', { name: 'Go to files' }).click()
	}
	else if (await login.isVisible()) {
		await page.getByLabel('User name').fill(userName)
		await page.getByLabel('Password').fill(password)
		await login.click()
	}
	await expect(upload).toBeVisible()
}

/** Creating tokens and managing users needs a recent sign-in; the stored session can be older than that. */
export async function confirmIdentity(page: Page) {
	const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
	const response = await page.request.post('/api/v1/account/confirm-identity', { data: { password: password }, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
	expect(response.status()).toBe(204)
}

/** Names of every loaded file in the Files grid or list, in order. The views only render rows near the viewport, so this scrolls through them and back. */
export async function loadedFileNames(page: Page) {
	return page.getByTestId('file-list').evaluate(async (list) => {
		let scroller = list.parentElement
		while (scroller && !['auto', 'scroll'].includes(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement
		if (!scroller) return []
		const start = scroller.scrollTop
		const seen = new Map<number, string>()
		const frame = () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
		scroller.scrollTop = 0
		for (;;) {
			await frame()
			for (const el of list.querySelectorAll<HTMLElement>('[data-index]')) {
				const name = el.querySelector('[data-file-id] [title]')?.getAttribute('title')
				if (name) seen.set(Number(el.dataset.index), name)
			}
			if (scroller.scrollTop + scroller.clientHeight >= scroller.scrollHeight - 1) break
			scroller.scrollTop += scroller.clientHeight / 2
		}
		scroller.scrollTop = start
		await frame()
		return [...seen].sort((a, b) => a[0] - b[0]).map(([, name]) => name)
	})
}

/** Expands a collapsible section in file details, such as Share links or Attachments. */
export async function openSection(detail: Locator, section: 'shares' | 'tags' | 'fields' | 'attachments') {
	const toggle = detail.getByTestId(`section-${section}-toggle`)
	await expect(async () => {
		if (await toggle.getAttribute('aria-expanded') !== 'true') await toggle.click()
		await expect(toggle).toHaveAttribute('aria-expanded', 'true', { timeout: 1000 })
	}).toPass()
}
