import { expect, test, type Page } from './base'
import { signIn } from './helpers'

const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGP4z8AARAwQCgAf7gP9i18U1AAAAABJRU5ErkJggg==', 'base64')

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
	const origin = new URL(page.url()).origin
	const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
	expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
	return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { steps: { id: string, settings: Record<string, unknown> }[] } }

test('save file: a workflow saves next to the original, then replaces it', async ({ page }) => {
	test.setTimeout(120_000)
	const run = Date.now().toString(36)
	await signIn(page)
	const folder = await call<{ id: string }>(page, 'POST', '/api/v1/folders', { name: `Photos ${run}` })
	const upload = await page.request.post(`/api/v1/uploads?folderId=${folder.id}`, {
		headers: { 'Origin': new URL(page.url()).origin, 'X-Avenvail-Request': '1' },
		multipart: { file: { name: `photo-${run}.png`, mimeType: 'image/png', buffer: png } },
	})
	expect(upload.ok(), await upload.text()).toBeTruthy()
	const file = await upload.json() as { id: string }

	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', {
		name: `e2e-${run}-webp`,
		definition: {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1' },
			steps: [
				{ id: 'load', type: 'avenvail.core.load-content@1', settings: {} },
				{ id: 'convert', type: 'avenvail.images.convert@1', settings: { content: { ref: 'steps.load.content' }, format: 'webp' } },
				{ id: 'save', type: 'avenvail.core.save-file@1', settings: { content: { ref: 'steps.convert.content' } } },
			],
			edges: [{ from: 'trigger', to: 'load' }, { from: 'load', to: 'convert' }, { from: 'convert', to: 'save' }],
		},
	})
	const settings = async () => (await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)).draft.steps.find(s => s.id === 'save')!.settings
	const publishAndRun = async () => {
		await call(page, 'POST', `/api/v1/workflows/${workflow.id}/publish`)
		const { runs } = await call<{ runs: { runId: string }[] }>(page, 'POST', `/api/v1/workflows/${workflow.id}/runs`, { fileIds: [file.id] })
		await expect.poll(async () => (await call<{ run: { state: string } }>(page, 'GET', `/api/v1/workflow-runs/${runs[0]!.runId}`)).run.state, { timeout: 30_000 }).toBe('succeeded')
	}
	const names = async () => (await call<{ items: { id: string, name: string }[] }>(page, 'GET', `/api/v1/files?folder=${folder.id}`)).items.filter(f => f.name.includes(run))

	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('node-save').click()
	const inspector = page.getByTestId('inspector')
	await inspector.getByTestId('step-configure').click()
	const dialog = page.getByTestId('step-configure-dialog')
	await dialog.getByTestId('folder-picker').click()
	await page.getByRole('option', { name: 'Same folder as the original file' }).click()
	await expect(dialog.getByTestId('folder-picker')).toContainText('Same folder as the original file')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await expect(inspector.getByTestId('summary-destination')).toContainText('Same folder as the original file')
	expect(await settings()).toMatchObject({ originalFolder: true })

	await call(page, 'POST', `/api/v1/workflows/${workflow.id}/publish`)
	await call(page, 'POST', `/api/v1/workflows/${workflow.id}/enable`)
	await publishAndRun()
	expect((await names()).map(f => f.name).sort()).toEqual([`photo-${run}.png`, `photo-${run}.webp`])

	await dialog.getByTestId('folder-picker').click()
	await page.getByRole('option', { name: 'All files', exact: true }).click()
	await expect.poll(settings).not.toHaveProperty('originalFolder')
	await dialog.getByRole('radio', { name: /The original file/ }).click()
	await expect(dialog.getByTestId('folder-picker')).toContainText('Keep the original\'s folder')
	await expect.poll(settings).toMatchObject({ replace: true })
	await publishAndRun()
	const after = await names()
	expect(after.map(f => f.name)).toEqual([`photo-${run}.webp`, `photo-${run}.webp`])
	expect(after.map(f => f.id)).toContain(file.id)

	await page.goto('/trash')
	await expect(page.getByText(`photo-${run}.png`)).toBeVisible()
})
