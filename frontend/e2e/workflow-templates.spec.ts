import AxeBuilder from '@axe-core/playwright'
import { expect, test } from './base'
import { signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

test('workflow templates: find one in the gallery, add it as a draft, download it and import it again', async ({ page }) => {
	test.setTimeout(90_000)
	const run = Date.now().toString(36)
	await signIn(page)
	async function createConnection(name: string) {
		const response = await page.request.post('/api/v1/connections', {
			headers,
			data: { typeId: 'avenvail.ai.openai-compatible', presetId: 'openai', name, settings: { baseUrl: 'https://ai.invalid/v1', apiKey: 'not-a-key' } },
		})
		expect(response.status(), await response.text()).toBe(201)
		return await response.json() as { id: string }
	}
	const connection = await createConnection(`Local ${run}`)
	// A single matching connection is selected automatically, leaving no unfinished settings on import.
	await createConnection(`Alternative ${run}`)

	await page.goto('/automations')
	await page.getByTestId('workflow-templates').click()
	await expect(page).toHaveURL(/\/automations\/templates$/)
	const grid = page.getByTestId('template-grid')
	await expect(grid).toContainText('Sort, name and tag screenshots')
	await page.getByTestId('template-search').fill('receipt merchant image')
	await expect(grid.locator('a')).toHaveCount(1)
	await page.getByTestId('template-card-extract-receipt-details').click()

	await expect(page).toHaveURL(/\/automations\/templates\/extract-receipt-details$/)
	await expect(page.getByTestId('template-title')).toHaveText('Extract receipt details')
	await expect(page.getByTestId('template-preview').getByTestId('workflow-canvas')).toBeVisible()
	await expect(page.getByTestId('template-overview')).toContainText('merchant, date and total')
	await expect(page.getByTestId('template-name')).toHaveValue('Extract receipt details')
	await page.getByTestId('template-name').fill(`e2e-${run}-receipts`)
	await expect(page.getByTestId('template-field-total')).toContainText('Number')
	await expect(page.getByTestId('template-resource-receipts')).toContainText('Receipts')
	await page.getByTestId('template-resource-ai').getByTestId('connection-picker').click()
	await page.getByRole('option', { name: `Local ${run}` }).click()
	const { violations } = await new AxeBuilder({ page }).include('[data-testid="template-detail"]').withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
	expect(violations.map(v => `${v.id}: ${v.nodes.map(n => n.target.join(' ')).join(', ')}`)).toEqual([])
	await page.getByTestId('template-create').click()

	await expect(page).toHaveURL(/\/automations\/[0-9a-f-]{36}/)
	await expect(page.getByText('Is this a receipt, invoice or order confirmation?').first()).toBeVisible()
	const id = page.url().split('/').pop()!.split('?')[0]!
	const detail = await (await page.request.get(`/api/v1/workflows/${id}`)).json() as { workflow: { publishedRevision: number | null }, draft: unknown }
	expect(detail.workflow.publishedRevision).toBeNull()
	expect(detail.draft).toMatchObject({ schemaVersion: 2 })
	expect(detail.draft).not.toHaveProperty('options.timeZone')
	expect(JSON.stringify(detail.draft)).toContain(connection.id)

	await page.getByTestId('workflow-more').click()
	const download = page.waitForEvent('download')
	await page.getByRole('menuitem', { name: 'Download as template' }).click()
	const file = await download
	expect(file.suggestedFilename()).toBe(`e2e-${run}-receipts.avenvail-template.json`)
	const path = await file.path()
	const { readFile } = await import('node:fs/promises')
	const text = await readFile(path, 'utf8')
	expect(text).toContain('"format": "avenvail.workflow-template"')
	expect(JSON.parse(text).definition.schemaVersion).toBe(2)
	expect(text).not.toContain(connection.id)

	await page.goto('/automations/templates')
	await page.getByTestId('template-file').setInputFiles({ name: 'receipts.json', mimeType: 'application/json', buffer: Buffer.from(text) })
	await expect(page).toHaveURL(/\/automations\/templates\/import$/)
	await expect(page.getByTestId('template-name')).toHaveValue(`e2e-${run}-receipts`)
	await page.getByTestId('template-name').fill(`e2e-${run}-imported`)
	await expect(page.getByTestId('template-resource-receipts')).toContainText('Receipts')
	await expect(page.getByTestId('template-unfinished')).toContainText('1 setting to finish in the editor')
	await page.getByTestId('template-create').click()
	await expect(page).toHaveURL(/\/automations\/[0-9a-f-]{36}/)
	await expect(page.getByText(`e2e-${run}-imported`).first()).toBeVisible()
	await expect(page.getByTestId('node-not-configured').first()).toBeVisible()
	const imported = await (await page.request.get(`/api/v1/workflows/${new URL(page.url()).pathname.split('/').pop()}`)).json()
	expect(imported.draft).toMatchObject({ schemaVersion: 2 })
	expect(imported.draft).not.toHaveProperty('options.timeZone')
})
