import { expect, test, type APIRequestContext, type Page } from './base'
import { loadedFileNames } from './helpers'

const liveStream = (url: URL) => url.pathname === '/api/v1/events'

test.describe.configure({ mode: 'parallel' })

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAEAAAAAwCAIAAAAuKetIAAAAQ0lEQVR42u3PQQkAAAgEsEtnMDMZ0Ap+hcEKLNXzWgQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQErhZfZ9EAhrelRAAAAABJRU5ErkJggg==', 'base64')

function unique() {
	return Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
}

async function folder(request: APIRequestContext, name: string) {
	const created = await request.post('/api/v1/folders', { headers, data: { name } })
	expect(created.status()).toBe(201)
	return (await created.json()).id as string
}

async function upload(request: APIRequestContext, folderId: string, name: string, buffer = Buffer.from(`${name}\n`), mimeType = 'text/plain') {
	const uploaded = await request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name, mimeType, buffer } } })
	expect(uploaded.status()).toBe(201)
	return (await uploaded.json()).id as string
}

/** Opens the folder and waits until the page's live stream has said it is ready. */
async function openLive(page: Page, folderId: string) {
	const ready = page.waitForResponse(r => r.url().includes('/api/v1/events') && r.status() === 200)
	await page.goto(`/?folder=${folderId}`)
	await ready
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
}

const card = (page: Page, name: string) => page.getByTestId('file-card').filter({ hasText: name })

test('uploads, renames, moves, tags and trash elsewhere show up without a reload', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-live`)
	const other = await folder(page.request, `e2e-${run}-elsewhere`)
	await openLive(page, folderId)

	const fileId = await upload(page.request, folderId, `live-${run}.txt`)
	await expect(card(page, `live-${run}.txt`)).toBeVisible({ timeout: 5000 })

	const detail = await (await page.request.get(`/api/v1/files/${fileId}`)).json()
	await page.request.patch(`/api/v1/files/${fileId}`, { headers, data: { name: `renamed-${run}.txt`, revision: detail.revision } })
	await expect(card(page, `renamed-${run}.txt`)).toBeVisible({ timeout: 5000 })

	await page.goto(`/?folder=${folderId}&q=${encodeURIComponent(`tag:live-${run}`)}`)
	await expect(page.getByTestId('file-card')).toHaveCount(0)
	await page.request.post(`/api/v1/files/${fileId}/tags`, { headers, data: { name: `live-${run}` } })
	await expect(card(page, `renamed-${run}.txt`)).toBeVisible({ timeout: 5000 })

	const moved = await (await page.request.get(`/api/v1/files/${fileId}`)).json()
	await page.request.post(`/api/v1/files/${fileId}/move`, { headers, data: { folderId: other, revision: moved.revision } })
	await expect(card(page, `renamed-${run}.txt`)).toHaveCount(0, { timeout: 5000 })

	await page.goto(`/?folder=${other}`)
	await expect(card(page, `renamed-${run}.txt`)).toBeVisible()
	await page.request.delete(`/api/v1/files/${fileId}`, { headers })
	await expect(card(page, `renamed-${run}.txt`)).toHaveCount(0, { timeout: 5000 })
})

test('a selected file moved elsewhere leaves the selection, and closing its details selects nothing', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-live`)
	const other = await folder(page.request, `e2e-${run}-elsewhere`)
	const first = await upload(page.request, folderId, `first-${run}.txt`)
	const second = await upload(page.request, folderId, `second-${run}.txt`)
	await openLive(page, folderId)

	await card(page, `first-${run}.txt`).click()
	await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(`first-${run}.txt`)
	const detail = await (await page.request.get(`/api/v1/files/${first}`)).json()
	await page.request.post(`/api/v1/files/${first}/move`, { headers, data: { folderId: other, revision: detail.revision } })
	await expect(card(page, `first-${run}.txt`)).toHaveCount(0, { timeout: 5000 })
	await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(`first-${run}.txt`)
	await expect(page.getByTestId('bulk-bar')).toBeHidden()
	await page.reload()
	await expect(card(page, `second-${run}.txt`)).toBeVisible()
	await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(`first-${run}.txt`)
	await page.goto(`${page.url()}&preview=${first}`)
	await expect(page.getByTestId('file-preview')).toBeVisible()
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('file-preview')).toBeHidden()
	await expect(page.getByTestId('bulk-bar')).toBeHidden()

	await card(page, `second-${run}.txt`).click({ modifiers: ['ControlOrMeta'] })
	await expect(page.getByTestId('bulk-bar')).toContainText('1 selected')
	await page.getByTestId('bulk-clear').click()

	await card(page, `second-${run}.txt`).click()
	const moved = await (await page.request.get(`/api/v1/files/${second}`)).json()
	await page.request.post(`/api/v1/files/${second}/move`, { headers, data: { folderId: other, revision: moved.revision } })
	await expect(card(page, `second-${run}.txt`)).toHaveCount(0, { timeout: 5000 })
	await page.getByRole('button', { name: 'Close details' }).first().click()
	await expect(page.getByTestId('file-detail')).toBeHidden()
	await expect(page.getByTestId('bulk-bar')).toBeHidden()
	await expect(page).not.toHaveURL(/[?&]file=/)
})

test('a processed preview appears on its own', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-preview`)
	await openLive(page, folderId)
	await upload(page.request, folderId, `preview-${run}.png`, png, 'image/png')
	await expect(card(page, `preview-${run}.png`).locator('img[src*="/thumbnail"]')).toBeVisible({ timeout: 15_000 })
})

test('two tabs both follow changes', async ({ page, context }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-tabs`)
	const second = await context.newPage()
	await openLive(page, folderId)
	await openLive(second, folderId)
	await upload(page.request, folderId, `both-${run}.txt`)
	await expect(card(page, `both-${run}.txt`)).toBeVisible({ timeout: 5000 })
	await expect(card(second, `both-${run}.txt`)).toBeVisible({ timeout: 5000 })
	await second.close()
})

test('changes made while disconnected show up after reconnecting', async ({ page, context }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-offline`)
	await openLive(page, folderId)

	await context.setOffline(true)
	await upload(page.request, folderId, `offline-${run}.txt`)
	await page.waitForTimeout(1000)
	await expect(card(page, `offline-${run}.txt`)).toHaveCount(0)
	await context.setOffline(false)
	await expect(card(page, `offline-${run}.txt`)).toBeVisible({ timeout: 20_000 })
})

test('many files arriving at once cost a few requests, not one each', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-burst`)
	await openLive(page, folderId)
	let listRequests = 0
	page.on('request', (r) => { if (r.url().includes('/api/v1/files?') || r.url().endsWith('/api/v1/files')) listRequests++ })

	await Promise.all(Array.from({ length: 30 }, (_, i) => upload(page.request, folderId, `burst-${run}-${i}.txt`)))
	await expect(page.getByTestId('result-count')).toHaveText('30 files', { timeout: 15_000 })
	expect(await loadedFileNames(page)).toHaveLength(30)
	expect(listRequests).toBeLessThanOrEqual(12)
})

test('the app works when the live stream is unavailable', async ({ page }) => {
	test.setTimeout(90_000)
	await page.route(liveStream, route => route.fulfill({ status: 503, body: '' }))
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-nostream`)
	await page.goto(`/?folder=${folderId}`)
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
	await page.getByTestId('file-input').setInputFiles({ name: `mine-${run}.txt`, mimeType: 'text/plain', buffer: Buffer.from('mine\n') })
	await expect(card(page, `mine-${run}.txt`)).toBeVisible({ timeout: 10_000 })

	await upload(page.request, folderId, `polled-${run}.txt`)
	await expect(card(page, `polled-${run}.txt`).or(page.getByTestId('new-files'))).toBeVisible({ timeout: 45_000 })
})

test('the guard reports a page that was refused a live stream', async ({ page, liveRefusals }) => {
	await page.route(liveStream, route => route.fulfill({ status: 429, body: '' }))
	await page.goto('/')
	await expect.poll(() => liveRefusals.length).toBeGreaterThan(0)
	liveRefusals.length = 0
	await page.unroute(liveStream)
})

test('a run page follows its steps without reloading', async ({ page }) => {
	const run = unique()
	const folderId = await folder(page.request, `e2e-${run}-run`)
	const fileId = await upload(page.request, folderId, `run-${run}.txt`)
	const created = await page.request.post('/api/v1/workflows', { headers, data: { name: `Live run ${run}`, definition: {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.manual@1' },
		steps: [
			{ id: 'wait', type: 'avenvail.core.wait@1', settings: { duration: 'PT3S' } },
			{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: `ran-${run}.txt` } },
		],
		edges: [{ from: 'trigger', to: 'wait' }, { from: 'wait', to: 'rename' }],
	} } })
	const workflowId = (await created.json()).id as string
	await page.request.post(`/api/v1/workflows/${workflowId}/publish`, { headers })
	await page.request.post(`/api/v1/workflows/${workflowId}/enable`, { headers })

	const started = await page.request.post(`/api/v1/workflows/${workflowId}/runs`, { headers, data: { fileIds: [fileId] } })
	const runId = (await started.json()).runs[0].runId as string
	const ready = page.waitForResponse(r => r.url().includes('/api/v1/events') && r.status() === 200)
	await page.goto(`/automations/runs/${runId}`)
	await ready
	await expect(page.getByTestId('run-step-rename')).toBeVisible({ timeout: 15_000 })
	await expect(page.getByTestId('run-state')).toHaveText('Succeeded', { timeout: 15_000 })
	await page.request.post(`/api/v1/workflows/${workflowId}/disable`, { headers })
})
