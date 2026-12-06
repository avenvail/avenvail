import type { Page } from '@playwright/test'
import { expect, test } from './base'
import { password, signIn, userName } from './helpers'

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
	await expect(page).toHaveURL(/\/share-target\?id=\d{13}-[0-9a-f-]{36}$/)
	const items = page.getByTestId('share-items')
	await expect(items.getByText(`shared-${run}.txt`)).toBeVisible()
	await expect(items.getByText(`Article ${run}.txt`)).toBeVisible()

	await page.getByTestId('share-upload').click()
	await expect(page).toHaveURL(/\/$/)
	const queue = page.getByTestId('upload-queue')
	await expect(queue.getByText(`shared-${run}.txt`)).toBeVisible()
	await expect(queue.getByText(`Article ${run}.txt`)).toBeVisible()
	await expect(page.getByTestId('file-list').getByText(`Article ${run}.txt`)).toBeVisible()
	await expect(page.getByTestId('file-list').getByRole('button', { name: `shared-${run}.txt 12 bytes` })).toBeVisible()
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
	await expect(page).toHaveURL(/\/share-target\?id=\d{13}-[0-9a-f-]{36}$/)
	await expect(page.getByTestId('share-items').getByText('Shared text.txt')).toBeVisible()
	await context.close()
})

test('two shares stay separate, and removing every item discards a share', async ({ page }) => {
	await signIn(page)
	await page.evaluate(() => navigator.serviceWorker.ready)
	await share(page, {}, [{ name: 'first.txt', type: 'text/plain', body: 'one' }])
	await expect(page.getByTestId('share-items').getByText('first.txt')).toBeVisible()
	const first = page.url()
	await share(page, {}, [{ name: 'second.txt', type: 'text/plain', body: 'two' }])
	await expect(page.getByTestId('share-items').getByText('second.txt')).toBeVisible()
	await expect(page.getByTestId('share-items').getByText('first.txt')).toHaveCount(0)
	expect(page.url()).not.toBe(first)

	await page.getByRole('button', { name: 'Remove second.txt' }).click()
	await expect(page.getByTestId('share-empty')).toBeVisible()
	await page.reload()
	await expect(page.getByTestId('share-empty')).toBeVisible()

	await page.goto(first)
	await expect(page.getByTestId('share-items').getByText('first.txt')).toBeVisible()
	expect(await page.evaluate(() => caches.keys())).toHaveLength(1)
})

test('signing out discards waiting shares', async ({ browser }) => {
	const context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const page = await context.newPage()
	await signIn(page)
	await page.evaluate(() => navigator.serviceWorker.ready)
	await share(page, {}, [{ name: 'left-behind.txt', type: 'text/plain', body: 'x' }])
	await expect(page.getByTestId('share-items').getByText('left-behind.txt')).toBeVisible()
	const waiting = page.url()

	await page.getByRole('button', { name: /admin/i }).first().click()
	await page.getByRole('menuitem', { name: 'Sign out' }).click()
	await expect(page.getByRole('button', { name: 'Sign in' })).toBeVisible()
	expect(await page.evaluate(() => caches.keys())).toEqual([])
	await signIn(page)
	await page.goto(waiting)
	await expect(page.getByTestId('share-empty')).toBeVisible()
	await context.close()
})

test('a share that failed while signed out still says so after sign-in', async ({ browser }) => {
	const context = await browser.newContext({ storageState: { cookies: [], origins: [] } })
	const page = await context.newPage()
	await page.goto('/share-target?error=1')
	await page.getByLabel('User name').fill(userName)
	await page.getByLabel('Password').fill(password)
	await page.getByRole('button', { name: 'Sign in' }).click()
	await expect(page).toHaveURL(/\/share-target\?error=1$/)
	await expect(page.getByText('The share couldn\'t be read')).toBeVisible()
	await context.close()
})

test('a share still being written survives another share arriving', async ({ page }) => {
	await signIn(page)
	await page.evaluate(() => navigator.serviceWorker.ready)
	const inProgress = await page.evaluate(async () => {
		const name = `avenvail-share-${Date.now()}-${crypto.randomUUID()}`
		await caches.open(name)
		return name
	})

	await share(page, {}, [{ name: 'meanwhile.txt', type: 'text/plain', body: 'x' }])
	await expect(page.getByTestId('share-items').getByText('meanwhile.txt')).toBeVisible()
	expect(await page.evaluate(() => caches.keys())).toContain(inProgress)

	await page.goto(`/share-target?id=${inProgress.slice('avenvail-share-'.length)}`)
	await expect(page.getByTestId('share-empty')).toBeVisible()
	expect(await page.evaluate(() => caches.keys())).toContain(inProgress)
})
