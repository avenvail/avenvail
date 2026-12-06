import { expect, test } from './base'

test('pasted text opens a paste that saves as a file in the open folder', async ({ page }) => {
	await page.goto('/')
	await expect(page.getByTestId('new-paste')).toBeVisible()
	const name = `e2e-paste-${Date.now()}`
	await page.evaluate((text) => {
		const data = new DataTransfer()
		data.setData('text/plain', text)
		document.body.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true }))
	}, 'echo "hello"\n')

	const dialog = page.getByRole('dialog', { name: 'New paste' })
	const editor = dialog.getByRole('textbox', { name: 'Text' })
	await expect(editor).toHaveText('echo "hello"')
	await expect(dialog.getByTestId('paste-language')).toHaveText('Shell')
	await expect(dialog.getByText('Detected')).toBeVisible()
	await editor.press('ControlOrMeta+End')
	await editor.pressSequentially('ls -la')
	await dialog.getByTestId('paste-name').fill(name)
	await dialog.getByRole('button', { name: 'Save paste' }).click()

	await expect(dialog).toBeHidden()
	await expect(page.getByText(`${name}.sh`).first()).toBeVisible()
})

test('choosing a language keeps it while typing', async ({ page }) => {
	await page.goto('/')
	await page.getByTestId('new-paste').click()
	const dialog = page.getByRole('dialog', { name: 'New paste' })
	await dialog.getByTestId('paste-language').click()
	await page.getByRole('option', { name: 'Markdown', exact: true }).click()
	await dialog.getByRole('textbox', { name: 'Text' }).pressSequentially('def main():\n')
	await page.waitForTimeout(500)
	await expect(dialog.getByTestId('paste-language')).toHaveText('Markdown')
	await expect(dialog.getByText('Detected')).toBeHidden()
})

test('a paste starts Paste saved workflows; an ordinary upload does not', async ({ page }) => {
	const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const folderId = (await (await page.request.post('/api/v1/folders', { headers, data: { name: `e2e-${run}-pastes` } })).json()).id as string
	const created = await page.request.post('/api/v1/workflows', {
		headers,
		data: {
			name: `Pastes ${run}`,
			definition: {
				schemaVersion: 1,
				kind: 'library',
				trigger: { type: 'avenvail.core.paste-saved@1', settings: { kind: 'code', folder: { id: folderId } } },
				steps: [{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: { template: `${run}-{{ trigger.language }}` } } }],
				edges: [{ from: 'trigger', to: 'rename' }],
			},
		},
	})
	const workflowId = (await created.json()).id as string
	expect((await page.request.post(`/api/v1/workflows/${workflowId}/publish`, { headers })).ok()).toBe(true)
	expect((await page.request.post(`/api/v1/workflows/${workflowId}/enable`, { headers })).ok()).toBe(true)

	const upload = await page.request.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `upload-${run}.py`, mimeType: 'text/plain', buffer: Buffer.from('print(1)\n') } } })
	expect(upload.status()).toBe(201)

	await page.goto(`/?folder=${folderId}`)
	await page.getByTestId('new-paste').click()
	const dialog = page.getByRole('dialog', { name: 'New paste' })
	await dialog.getByRole('textbox', { name: 'Text' }).pressSequentially('def main():\n    print("hi")\n')
	await expect(dialog.getByTestId('paste-language')).toHaveText('Python')
	await dialog.getByRole('button', { name: 'Save paste' }).click()

	await expect(page.getByTestId('file-card').filter({ hasText: `${run}-Python.py` })).toBeVisible({ timeout: 20_000 })
	await expect(page.getByTestId('file-card').filter({ hasText: `upload-${run}.py` })).toBeVisible()
	await page.request.post(`/api/v1/workflows/${workflowId}/disable`, { headers })
})
