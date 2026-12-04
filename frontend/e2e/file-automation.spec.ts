import { expect, test, type APIRequestContext } from '@playwright/test'
import { signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

async function publish(request: APIRequestContext, name: string, definition: object) {
	const created = await request.post('/api/v1/workflows', { headers, data: { name, definition } })
	expect(created.status()).toBe(201)
	const id = (await created.json()).id as string
	expect((await request.post(`/api/v1/workflows/${id}/publish`, { headers })).ok()).toBe(true)
	expect((await request.post(`/api/v1/workflows/${id}/enable`, { headers })).ok()).toBe(true)
	return id
}

test('files show a running workflow, then its changes; a failed run links to the run', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	await signIn(page)

	const folder = await page.request.post('/api/v1/folders', { headers, data: { name: `e2e-${run}-processing` } })
	const folderId = (await folder.json()).id as string
	const slow = await publish(page.request, `Slow ${run}`, {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { folder: { id: folderId } } },
		steps: [
			{ id: 'wait', type: 'avenvail.core.wait@1', settings: { duration: 'PT4S' } },
			{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: `done-${run}.txt` } },
		],
		edges: [{ from: 'trigger', to: 'wait' }, { from: 'wait', to: 'rename' }],
	})

	const upload = await page.request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `e2e-${run}.txt`, mimeType: 'text/plain', buffer: Buffer.from('slow\n') } } })
	expect(upload.status()).toBe(201)
	const fileId = (await upload.json()).id as string

	await page.goto(`/?folder=${folderId}&file=${fileId}`)
	const card = page.getByTestId('file-card').filter({ hasText: `e2e-${run}.txt` })
	await expect(card.getByTestId('file-automation')).toHaveAttribute('data-state', 'running')
	const detail = page.getByTestId('file-detail')
	await expect(detail.getByTestId('file-runs')).toContainText(`Slow ${run}`)

	await expect(page.getByTestId('file-card').filter({ hasText: `done-${run}.txt` })).toBeVisible({ timeout: 20_000 })
	await expect(page.getByTestId('file-automation')).toHaveCount(0)
	await expect(detail.getByTestId('file-name')).toHaveText(`done-${run}.txt`)
	await expect(detail.getByTestId('file-runs')).toHaveCount(0)
	await page.request.post(`/api/v1/workflows/${slow}/disable`, { headers })

	const broken = await publish(page.request, `Broken ${run}`, {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.manual@1' },
		steps: [{ id: 'wait', type: 'avenvail.core.wait@1', settings: {} }],
		edges: [{ from: 'trigger', to: 'wait' }],
	})
	const started = await page.request.post(`/api/v1/workflows/${broken}/runs`, { headers, data: { fileIds: [fileId] } })
	const runId = (await started.json()).runs[0].runId as string
	await page.reload()
	await expect(detail.getByTestId('file-runs')).toContainText('Failed', { timeout: 20_000 })
	await expect(page.getByTestId('file-card').filter({ hasText: `done-${run}.txt` }).getByTestId('file-automation')).toHaveAttribute('data-state', 'failed')
	await detail.getByTestId('file-run-link').click()
	await expect(page).toHaveURL(new RegExp(`/automations/runs/${runId}`))
	await page.request.post(`/api/v1/workflows/${broken}/disable`, { headers })
})

test('a file is sent to a Tag added workflow from its right-click menu', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	await signIn(page)

	const folder = await page.request.post('/api/v1/folders', { headers, data: { name: `e2e-${run}-send` } })
	const folderId = (await folder.json()).id as string
	const upload = await page.request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `e2e-${run}.txt`, mimeType: 'text/plain', buffer: Buffer.from('send\n') } } })
	const fileId = (await upload.json()).id as string
	const tag = await page.request.post('/api/v1/tags', { headers, data: { name: `e2e-${run}` } })
	const tagId = (await tag.json()).id as string
	await page.request.post('/api/v1/files/bulk', { headers, data: { ids: [fileId], action: 'tag', tag: `e2e-${run}` } })
	const name = `Tagged ${run}`
	const workflow = await publish(page.request, name, {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.tag-added@1', settings: { tags: [{ id: tagId }] } },
		steps: [{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: { template: 'sent-{{ trigger.tag.name }}' } } }],
		edges: [{ from: 'trigger', to: 'rename' }],
	})

	await page.goto(`/?folder=${folderId}`)
	await page.getByTestId('file-card').filter({ hasText: `e2e-${run}.txt` }).click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'Send to workflow' }).click()
	await page.getByRole('menuitem', { name }).click()
	await expect(page.getByText(`Started ${name} on 1 file`, { exact: true })).toBeVisible()
	await expect(page.getByTestId('file-card').filter({ hasText: `sent-e2e-${run}.txt` })).toBeVisible({ timeout: 20_000 })
	await page.request.post(`/api/v1/workflows/${workflow}/disable`, { headers, data: {} })
})

test('a file sent to an intake workflow is replaced after confirming', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	await signIn(page)

	const folder = await page.request.post('/api/v1/folders', { headers, data: { name: `e2e-${run}-intake` } })
	const folderId = (await folder.json()).id as string
	const upload = await page.request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `e2e-${run}.txt`, mimeType: 'text/plain', buffer: Buffer.from('intake\n') } } })
	const fileId = (await upload.json()).id as string
	const name = `Intake ${run}`
	const workflow = await publish(page.request, name, {
		schemaVersion: 1,
		kind: 'intake',
		trigger: { type: 'avenvail.core.file-received@1', settings: { tokens: [crypto.randomUUID()] } },
		steps: [{ id: 'save', type: 'avenvail.core.save-file@1', settings: { content: { ref: 'trigger.content' }, primary: true, name: `replaced-${run}.txt` } }],
		edges: [{ from: 'trigger', to: 'save' }],
	})

	await page.goto(`/?folder=${folderId}`)
	await page.getByTestId('file-card').filter({ hasText: `e2e-${run}.txt` }).click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'Send to workflow' }).click()
	await page.getByRole('menuitem', { name }).click()
	const dialog = page.getByRole('dialog')
	await expect(dialog).toContainText(`Send 1 file to ${name}?`)
	await expect(dialog).toContainText('the original goes to Trash')
	await dialog.getByTestId('send-replace-confirm').click()
	await expect(page.getByText(`Started ${name} on 1 file`, { exact: true })).toBeVisible()
	await expect(page.getByTestId('file-card').filter({ hasText: `replaced-${run}.txt` })).toBeVisible({ timeout: 20_000 })
	await expect(page.getByTestId('file-card').filter({ hasText: `e2e-${run}.txt` })).toHaveCount(0)
	const trash = await (await page.request.get('/api/v1/trash')).json()
	expect(trash.items.map((i: { id: string }) => i.id)).toContain(fileId)
	await page.request.post(`/api/v1/workflows/${workflow}/disable`, { headers, data: {} })
})
