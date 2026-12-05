import { expect, test } from './base'
import { signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

test('search finds words across tags, fields and attachments and keeps the folder', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const r = page.request
	await signIn(page)

	const folderId = (await (await r.post('/api/v1/folders', { headers, data: { name: `Search-${run}` } })).json()).id as string
	const upload = await r.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `${run}-photo.txt`, mimeType: 'text/plain', buffer: Buffer.from('x\n') } } })
	expect(upload.status()).toBe(201)
	const id = (await upload.json()).id as string
	const field = await r.post('/api/v1/fields', { headers, data: { label: `Alt ${run}`, type: 'long-text' } })
	expect(field.status()).toBe(201)
	const fieldId = (await field.json()).id as string
	expect((await r.put(`/api/v1/files/${id}/fields/${fieldId}`, { headers, data: { value: `heron${run} in the reeds` } })).ok()).toBe(true)
	expect((await r.post(`/api/v1/files/${id}/tags`, { headers, data: { name: `pond${run}` } })).ok()).toBe(true)

	await page.goto(`/?folder=${folderId}`)
	const search = page.getByTestId('file-search')
	await search.fill(`pond${run} heron${run}`)
	await expect(page).toHaveURL(new RegExp(`folder=${folderId}`))
	const list = page.getByTestId('file-list')
	await expect(list.getByText(`${run}-photo.txt`)).toBeVisible()
	await expect(list.getByTestId('search-snippet')).toHaveAttribute('title', new RegExp(`heron${run}`))

	await search.fill('')
	await expect(page).not.toHaveURL(/[?&]q=/)
	await expect(page).toHaveURL(new RegExp(`folder=${folderId}`))
	await expect(list.getByText(`${run}-photo.txt`)).toBeVisible()
})

test('syntax, filter builder, problems, Best match and View all results describe one query', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const r = page.request
	await signIn(page)

	const folderId = (await (await r.post('/api/v1/folders', { headers, data: { name: `Syntax-${run}` } })).json()).id as string
	const rating = (await (await r.post('/api/v1/fields', { headers, data: { label: `Rating ${run}`, type: 'number', key: `rating-${run}` } })).json()).id as string
	for (const [name, value] of [['low', 2], ['high', 5]] as const) {
		const upload = await r.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `${run}-${name}.txt`, mimeType: 'text/plain', buffer: Buffer.from('x\n') } } })
		const id = (await upload.json()).id as string
		expect((await r.put(`/api/v1/files/${id}/fields/${rating}`, { headers, data: { value } })).ok()).toBe(true)
	}

	await page.goto(`/?folder=${folderId}`)
	const search = page.getByTestId('file-search')
	const list = page.getByTestId('file-list')
	await search.fill(`rating-${run}>3`)
	await expect(list.getByText(`${run}-high.txt`)).toBeVisible()
	await expect(list.getByText(`${run}-low.txt`)).toBeHidden()
	await expect(page.getByRole('button', { name: `Edit filter Rating ${run} > 3` })).toBeVisible()

	await page.getByTestId('filters-button').click()
	const builder = page.getByTestId('filter-builder')
	await builder.getByTestId('filter-operator').click()
	await page.getByRole('option', { name: 'is less than' }).click()
	await page.keyboard.press('Escape')
	await expect(search).toHaveValue(`rating-${run}<3`)
	await expect(list.getByText(`${run}-low.txt`)).toBeVisible()
	await expect(list.getByText(`${run}-high.txt`)).toBeHidden()
	await expect(page).toHaveURL(new RegExp(`folder=${folderId}`))

	await search.fill(`nope-${run}:x`)
	await expect(page.getByTestId('search-invalid')).toContainText(`No field has the key nope-${run}`)
	await page.getByRole('button', { name: `Remove filter nope-${run}:x` }).click()
	await expect(search).toHaveValue('')

	const sort = page.getByRole('combobox', { name: 'Sort' })
	await sort.click()
	await page.getByRole('option', { name: 'Name (A–Z)' }).click()
	await search.fill(`${run}-high`)
	await expect(sort).toHaveText('Best match')
	await search.fill('')
	await expect(sort).toHaveText('Name (A–Z)')

	await page.keyboard.press('ControlOrMeta+k')
	const palette = page.getByRole('dialog', { name: 'Search' })
	await palette.getByRole('textbox').fill(run)
	await palette.getByRole('option').filter({ hasText: `View all results for “${run}”` }).click()
	await expect(page).toHaveURL(new RegExp(`q=${run}`))
	await expect(page).not.toHaveURL(/folder=/)
	await expect(list.getByText(`${run}-high.txt`)).toBeVisible()
})

test('Ctrl K finds workflows and connections by name and opens them', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const r = page.request
	await signIn(page)

	const workflow = await r.post('/api/v1/workflows', { headers, data: { name: `Palette ${run} cleanup`, definition: { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps: [], edges: [] } } })
	expect(workflow.status(), await workflow.text()).toBe(201)
	const workflowId = (await workflow.json()).id as string
	const connection = await r.post('/api/v1/connections', { headers, data: { typeId: 'avenvail.ai.openai-compatible', presetId: 'openai', name: `Palette ${run} AI`, settings: { baseUrl: 'https://ai.invalid/v1', apiKey: 'not-a-key' } } })
	expect(connection.status(), await connection.text()).toBe(201)
	const connectionId = (await connection.json()).id as string

	await page.goto('/')
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
	await page.keyboard.press('ControlOrMeta+k')
	const palette = page.getByRole('dialog', { name: 'Search' })
	await palette.getByRole('textbox').fill(`palette ${run}`)
	await expect(palette.getByRole('group', { name: 'Connections' }).getByRole('option', { name: `Palette ${run} AI` })).toBeVisible()
	await palette.getByRole('group', { name: 'Workflows' }).getByRole('option', { name: `Palette ${run} cleanup` }).click()
	await expect(page).toHaveURL(new RegExp(`/automations/${workflowId}`))

	await page.keyboard.press('ControlOrMeta+k')
	await palette.getByRole('textbox').fill(`${run} AI`)
	await palette.getByRole('option', { name: `Palette ${run} AI` }).click()
	await expect(page).toHaveURL(new RegExp(`/automations/connections/${connectionId}`))
})
