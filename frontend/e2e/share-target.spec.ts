import type { Page } from '@playwright/test'
import { expect, test } from './base'
import { signIn } from './helpers'

async function share(page: Page, fields: Record<string, string>, files: { name: string, type: string, body: string }[]) {
	await page.evaluate(({ fields, files }) => {
		const form = document.createElement('form')
		form.method = 'post'
		form.enctype = 'multipart/form-data'
		form.action = '/share-target'
		for (const [name, value] of Object.entries(fields)) {
			const input = document.createElement('input')
			input.type = 'hidden'
			input.name = name
			input.value = value
			form.append(input)
		}
		const input = document.createElement('input')
		input.type = 'file'
		input.name = 'files'
		input.multiple = true
		const list = new DataTransfer()
		for (const f of files) list.items.add(new File([f.body], f.name, { type: f.type }))
		input.files = list.files
		form.append(input)
		document.body.append(form)
		form.submit()
	}, { fields, files })
}

test('the app is installable and its service worker only takes shares', async ({ page, request }) => {
	await signIn(page)
	const manifest = await (await request.get('/manifest.webmanifest')).json()
	expect(manifest.share_target).toMatchObject({ action: '/share-target', method: 'POST', enctype: 'multipart/form-data' })
	await expect(page.locator('link[rel="manifest"]')).toHaveAttribute('href', '/manifest.webmanifest')
	expect(await page.evaluate(async () => (await navigator.serviceWorker.ready).active?.scriptURL)).toMatch(/\/sw\.js$/)
	expect(await page.evaluate(() => caches.keys())).toEqual([])
})

test('files and links shared to the app upload to Files', async ({ page }) => {
	await signIn(page)
	await page.evaluate(() => navigator.serviceWorker.ready)
	const run = Date.now().toString(36)

	await share(page, { title: `Article ${run}`, text: 'Worth reading', url: 'https://example.test/article' }, [
		{ name: `shared-${run}.txt`, type: 'text/plain', body: 'shared bytes' },
	])
	await expect(page).toHaveURL(/\/share-target\?received=1$/)
	const items = page.getByTestId('share-items')
	await expect(items.getByText(`shared-${run}.txt`)).toBeVisible()
	await expect(items.getByText(`Article ${run}.txt`)).toBeVisible()

	await page.getByTestId('share-upload').click()
	await expect(page).toHaveURL(/\/$/)
	const queue = page.getByTestId('upload-queue')
	await expect(queue.getByText(`shared-${run}.txt`)).toBeVisible()
	await expect(queue.getByText(`Article ${run}.txt`)).toBeVisible()
	await expect(page.getByTestId('file-list').getByText(`Article ${run}.txt`)).toBeVisible()
	expect(await page.evaluate(() => caches.keys())).toEqual([])

	await page.goto('/share-target')
	await expect(page.getByTestId('share-empty')).toBeVisible()
})

test('a share that arrives while signed out waits for sign-in', async ({ browser }) => {
	const context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const page = await context.newPage()
	await page.goto('/login')
	await page.evaluate(() => navigator.serviceWorker.ready)
	const run = Date.now().toString(36)

	await share(page, { title: '', text: `note ${run}`, url: '' }, [])
	await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible()
	await signIn(page)
	await expect(page).toHaveURL(/\/share-target$/)
	await expect(page.getByTestId('share-items').getByText('Shared text.txt')).toBeVisible()
	await context.close()
})
