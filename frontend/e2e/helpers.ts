import { expect, type Page } from '@playwright/test'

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
