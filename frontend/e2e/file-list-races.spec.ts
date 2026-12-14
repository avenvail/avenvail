import { expect, test, type APIRequestContext, type Page } from './base'
import { loadedFileNames } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

function unique() {
	return Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
}

async function folder(request: APIRequestContext, name: string) {
	const created = await request.post('/api/v1/folders', { headers, data: { name } })
	expect(created.status()).toBe(201)
	return (await created.json()).id as string
}

async function upload(request: APIRequestContext, folderId: string, name: string, body = `${name}\n`) {
	const uploaded = await request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name, mimeType: 'text/plain', buffer: Buffer.from(body) } } })
	expect(uploaded.status()).toBe(201)
	return (await uploaded.json()).id as string
}

/** Uploads one after another, so each file has its own upload time. */
async function uploadMany(request: APIRequestContext, folderId: string, names: string[], body = (i: number) => `${names[i]}\n`) {
	const ids: string[] = []
	for (const [i, name] of names.entries()) ids.push(await upload(request, folderId, name, body(i)))
	return ids
}

async function rename(request: APIRequestContext, id: string, name: string) {
	const detail = await (await request.get(`/api/v1/files/${id}`)).json()
	expect((await request.patch(`/api/v1/files/${id}`, { headers, data: { name, revision: detail.revision } })).ok()).toBe(true)
}

async function openLive(page: Page, path: string) {
	const ready = page.waitForResponse(r => r.url().includes('/api/v1/events') && r.status() === 200)
	await page.goto(path)
	await ready
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
}

const cards = (page: Page) => page.getByTestId('file-card')
const card = (page: Page, name: string) => cards(page).filter({ hasText: name })
const names = loadedFileNames
const loadedCount = async (page: Page) => (await names(page)).length

async function scrollTo(page: Page, where: 'top' | 'bottom') {
	await page.locator('[data-file-id]').first().evaluate((el, where) => {
		let node: HTMLElement | null = el
		while (node && node.scrollHeight <= node.clientHeight) node = node.parentElement
		node?.scrollTo({ top: where === 'top' ? 0 : node.scrollHeight })
	}, where)
}

const scrollToTop = (page: Page) => scrollTo(page, 'top')

function isPage(href: string, sort?: string) {
	const url = new URL(href)
	return url.pathname === '/api/v1/files' && !url.searchParams.has('cursor') && !url.searchParams.has('limit') && url.searchParams.get('sort') === (sort ?? null)
}

function delay(ms: number) {
	return new Promise(resolve => setTimeout(resolve, ms))
}

test('a slow response for an earlier search never replaces a later one', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-race`)
	await upload(page.request, folderId, `apple-${run}.txt`)
	await upload(page.request, folderId, `banana-${run}.txt`)
	await openLive(page, `/?folder=${folderId}`)
	await expect.poll(() => loadedCount(page)).toBe(2)

	await page.route(url => url.pathname === '/api/v1/files' && url.searchParams.get('q') === 'apple', async (route) => {
		await delay(2000)
		await route.continue().catch(() => {})
	})
	const search = page.getByTestId('file-search')
	await search.fill('apple')
	await expect(page).toHaveURL(/q=apple/)
	await search.fill('banana')
	await expect(page).toHaveURL(/q=banana/)
	await expect(card(page, `banana-${run}.txt`)).toBeVisible()
	await delay(2500)
	await expect.poll(() => loadedCount(page)).toBe(1)
	await expect(card(page, `banana-${run}.txt`)).toBeVisible()
	await expect(search).toHaveValue('banana')
	await expect(page.getByTestId('result-count')).toHaveText(/^1 matching file/)
})

test('newest first: load more, then live uploads, renames and trash keep every file exactly once', async ({ page }) => {
	test.setTimeout(120_000)
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-pages`)
	const ids = await uploadMany(page.request, folderId, Array.from({ length: 62 }, (_, i) => `p-${String(i).padStart(3, '0')}-${run}.txt`))
	const firstPage = page.waitForResponse(r => isPage(r.url()))
	await openLive(page, `/?folder=${folderId}`)
	expect((await (await firstPage).json()).items).toHaveLength(60)
	await expect(page.getByTestId('load-more')).toBeAttached()
	await scrollTo(page, 'bottom')
	await expect(page.getByTestId('load-more')).toHaveCount(0)
	await expect.poll(() => loadedCount(page)).toBe(62)

	await rename(page.request, ids[0]!, `renamed-${run}.txt`)
	await expect(card(page, `renamed-${run}.txt`)).toBeVisible({ timeout: 5000 })
	await page.request.delete(`/api/v1/files/${ids[1]}`, { headers })
	await expect(card(page, `p-001-${run}.txt`)).toHaveCount(0, { timeout: 5000 })
	await expect(page.getByTestId('result-count')).toHaveText('61 files')

	await scrollToTop(page)
	await upload(page.request, folderId, `new-${run}.txt`)
	await expect(card(page, `new-${run}.txt`)).toBeVisible({ timeout: 5000 })
	await expect(page.getByTestId('result-count')).toHaveText('62 files')
	const shown = await names(page)
	expect(shown).toHaveLength(62)
	expect(new Set(shown).size).toBe(62)
	expect(shown[0]).toBe(`new-${run}.txt`)
	expect(shown.at(-1)).toBe(`renamed-${run}.txt`)
})

test('size order: load more, then live uploads and trash keep the order and the count', async ({ page }) => {
	test.setTimeout(120_000)
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-sizes`)
	const fileNames = Array.from({ length: 62 }, (_, i) => `s-${String(i).padStart(3, '0')}-${run}.txt`)
	const ids = await uploadMany(page.request, folderId, fileNames, i => 'x'.repeat(10 + i))
	await openLive(page, `/?folder=${folderId}`)
	await page.getByRole('combobox', { name: 'Sort' }).click()
	await page.getByRole('option', { name: 'Smallest first' }).click()
	await scrollTo(page, 'bottom')
	await expect.poll(() => loadedCount(page)).toBe(62)
	expect(await names(page)).toEqual(fileNames)

	await page.request.delete(`/api/v1/files/${ids[61]}`, { headers })
	await expect(card(page, fileNames[61]!)).toHaveCount(0, { timeout: 5000 })
	await expect(page.getByTestId('result-count')).toHaveText('61 files')

	await scrollToTop(page)
	await upload(page.request, folderId, `tiny-${run}.txt`, 'x')
	await expect(page.getByTestId('new-files')).toHaveText('1 new file', { timeout: 5000 })
	await expect(card(page, `tiny-${run}.txt`)).toHaveCount(0)
	await page.getByTestId('new-files').click()
	await expect(card(page, `tiny-${run}.txt`)).toBeVisible()
	const shown = await names(page)
	expect(shown[0]).toBe(`tiny-${run}.txt`)
	expect(new Set(shown).size).toBe(shown.length)
	await expect(page.getByTestId('result-count')).toHaveText('62 files')
})

test('name order: a file renamed elsewhere moves to its sorted place', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-names`)
	const ids = await uploadMany(page.request, folderId, ['a', 'b', 'c', 'd'].map(n => `${n}-${run}.txt`))
	await openLive(page, `/?folder=${folderId}`)
	await page.getByRole('combobox', { name: 'Sort' }).click()
	await page.getByRole('option', { name: 'Name (A–Z)' }).click()
	await expect.poll(() => names(page)).toEqual(['a', 'b', 'c', 'd'].map(n => `${n}-${run}.txt`))

	await rename(page.request, ids[0]!, `z-${run}.txt`)
	await expect(card(page, `z-${run}.txt`)).toBeVisible({ timeout: 5000 })
	await expect.poll(() => names(page), { timeout: 5000 }).toEqual(['b', 'c', 'd', 'z'].map(n => `${n}-${run}.txt`))
})

test('a selection beyond the loaded page survives a re-sort and a bulk action, then bulk trash and undo clear it', async ({ page }) => {
	test.setTimeout(120_000)
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-selection`)
	await uploadMany(page.request, folderId, Array.from({ length: 62 }, (_, i) => `q-${String(i).padStart(3, '0')}-${run}.txt`))
	await openLive(page, `/?folder=${folderId}`)
	await expect(page.getByTestId('load-more')).toBeAttached()
	await scrollTo(page, 'bottom')
	await expect(page.getByTestId('load-more')).toHaveCount(0)
	await scrollToTop(page)
	await cards(page).first().click()
	await page.keyboard.press('ControlOrMeta+a')
	await expect(page.getByTestId('bulk-count')).toHaveText('62 selected')

	await page.getByRole('combobox', { name: 'Sort' }).click()
	const resorted = page.waitForResponse(r => isPage(r.url(), 'oldest'))
	await page.getByRole('option', { name: 'Oldest uploaded' }).click()
	expect((await (await resorted).json()).items).toHaveLength(60)
	await expect(page.getByTestId('bulk-count')).toHaveText('62 selected')

	await page.getByTestId('bulk-tag').click()
	await page.getByPlaceholder('Add or remove a tag…').fill(`sel-${run}`)
	await page.getByRole('option', { name: `Create tag “sel-${run}”` }).click()
	await expect(page.getByText(`Tagged sel-${run}`, { exact: true })).toBeVisible()
	await expect(page.getByTestId('bulk-count')).toHaveText('62 selected')
	const tagged = await (await page.request.get('/api/v1/files', { params: { q: `tag:sel-${run}`, limit: 200 } })).json()
	expect(tagged.total).toBe(62)

	await page.getByTestId('bulk-more').click()
	await page.getByRole('menuitem', { name: 'Delete 62 files' }).click()
	await page.getByTestId('bulk-trash-confirm').click()
	await expect(page.getByTestId('bulk-bar')).toHaveCount(0)
	await expect(cards(page)).toHaveCount(0)
	await page.getByRole('button', { name: 'Undo' }).click()
	await expect.poll(() => loadedCount(page)).toBe(62)
	await expect(page.getByTestId('result-count')).toHaveText('62 files')
	await expect(page.getByTestId('bulk-bar')).toHaveCount(0)
})
