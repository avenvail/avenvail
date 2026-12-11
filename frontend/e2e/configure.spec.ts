import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from './base'
import { signIn } from './helpers'

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
	const origin = new URL(page.url()).origin
	const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
	expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
	return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { trigger: unknown, steps: { id: string, type: string, settings: Record<string, unknown> }[], edges: unknown[] } }

test('configure: the summary sidebar and tabbed editor share the draft, keep category ids and check the model', async ({ page }) => {
	test.setTimeout(120_000)
	const run = Date.now().toString(36)
	await signIn(page)
	const connection = await call<{ id: string }>(page, 'POST', '/api/v1/connections', {
		typeId: 'avenvail.ai.openai-compatible',
		presetId: 'ollama',
		name: `AI ${run}`,
		allowPrivateNetwork: true,
		settings: { baseUrl: 'http://127.0.0.1:9/v1', defaultModel: `blind-${run}` },
	})
	await call(page, 'PUT', `/api/v1/connections/${connection.id}/models/features`, { model: `blind-${run}`, features: { images: false } })

	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-configure`, kind: 'intake' })
	const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	const draft = detail.draft
	draft.steps = [
		{ id: 'sort', type: 'avenvail.ai.classify@1', settings: { connection: { id: connection.id } } },
		{ id: 'read', type: 'avenvail.ai.extract@1', settings: { connection: { id: connection.id } } },
		...draft.steps,
	]
	const save = draft.steps.find(s => s.type.startsWith('avenvail.core.save-file'))!
	draft.edges = [{ from: 'trigger', port: 'next', to: 'sort' }, { from: 'sort', port: 'next', to: 'read' }, { from: 'read', port: 'next', to: save.id }]
	await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: draft })

	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('node-sort').click()
	const inspector = page.getByTestId('inspector')
	await expect(inspector.getByTestId('step-summaries')).toBeVisible()
	await expect(inspector.getByTestId('category-name')).toHaveCount(0)
	await inspector.getByTestId('step-configure').click()

	const dialog = page.getByTestId('step-configure-dialog')
	await expect(dialog).toBeVisible()
	await expect(dialog.getByRole('tab')).toHaveText(['Configuration', 'Advanced', 'Outputs', 'Test'])
	await expect(dialog.getByTestId('section-categories')).toContainText('What categories should the AI choose from?')

	const categories = dialog.getByTestId('ai-categories')
	await categories.getByTestId('category-add').click()
	await expect(categories.getByTestId('category-name')).toBeFocused()
	await page.keyboard.type('Receipts')
	await categories.getByTestId('category-description').fill('Receipts and invoices from shops.')
	await expect(categories.getByTestId('category-explain')).toContainText('Receipts')
	await categories.getByTestId('category-name').fill('Receipts and bills')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	let saved = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	expect(saved.draft.steps.find(s => s.id === 'sort')!.settings.categories).toEqual([{ id: 'receipts', label: 'Receipts and bills', description: 'Receipts and invoices from shops.' }])
	await expect(inspector.getByTestId('summary-categories')).toContainText('Receipts and bills')
	await expect(page.getByTestId('node-sort').getByTestId('node-summary')).toHaveText('Receipts and bills')

	await dialog.getByRole('tab', { name: 'Advanced' }).click()
	await expect(dialog.getByTestId('section-generation')).toBeVisible()
	await dialog.getByRole('tab', { name: 'Configuration' }).click()
	await expect(categories.getByTestId('category-name')).toHaveValue('Receipts and bills')

	const a11y = await new AxeBuilder({ page }).include('[data-testid="step-configure-dialog"]').analyze()
	expect(a11y.violations.map(v => v.id)).toEqual([])

	await dialog.getByTestId('configure-done').click()
	await expect(dialog).toBeHidden()

	await page.getByTestId('canvas-fit').click()
	await page.getByTestId('node-read').dblclick()
	await expect(dialog).toBeVisible()
	await expect(dialog.getByTestId('step-title')).toHaveText('AI extract')
	const values = dialog.getByTestId('ai-values')
	await values.getByTestId('value-add').click()
	await expect(values.getByTestId('value-name')).toBeFocused()
	await page.keyboard.type('Total')
	await values.getByTestId('value-type').click()
	await page.getByRole('option', { name: 'Number', exact: true }).click()
	await expect(values.getByTestId('value-preview')).toContainText('48.72')

	await dialog.getByTestId('add-image').click()
	await page.getByTestId('value-search').fill('content')
	await page.getByTestId('value-tree').getByRole('option').first().click()
	const checks = dialog.getByTestId('ai-model-checks')
	await expect(checks.locator('[data-support="unsupported"]')).toContainText('images')
	await dialog.getByTestId('inspector-close').click()
	await expect(dialog).toBeHidden()

	await page.getByTestId('workflow-publish').click()
	await expect(page.getByText(`blind-${run} doesn't support images`).first()).toBeVisible()
	saved = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	expect(saved.draft.steps.find(s => s.id === 'read')!.settings.fields).toEqual([{ key: 'total', label: 'Total', type: 'number' }])
})

test('configure: a new classify step names its first category from what you type', async ({ page }) => {
	const run = Date.now().toString(36)
	await signIn(page)
	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-classify`, kind: 'intake' })
	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('add-step').click()
	await page.getByPlaceholder('Search steps…').fill('classify')
	await page.getByTestId('node-picker').getByRole('option').first().click()
	await page.getByTestId('inspector').getByTestId('step-configure').click()
	const dialog = page.getByTestId('step-configure-dialog')
	await dialog.getByTestId('category-name').fill('Fruit')
	await dialog.getByTestId('category-name').blur()
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	const saved = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	expect(saved.draft.steps.find(s => s.type.startsWith('avenvail.ai.classify'))!.settings.categories).toEqual([{ id: 'fruit', label: 'Fruit' }])
	await expect(dialog.getByText('Id is required')).toHaveCount(0)
})

test('configure: a new extract step keys its first value from what you type', async ({ page }) => {
	const run = Date.now().toString(36)
	await signIn(page)
	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-extract`, kind: 'intake' })
	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('add-step').click()
	await page.getByPlaceholder('Search steps…').fill('AI extract')
	await page.getByTestId('node-picker').getByRole('option', { name: /AI extract/ }).first().click()
	await page.getByTestId('inspector').getByTestId('step-configure').click()
	const dialog = page.getByTestId('step-configure-dialog')
	await dialog.getByTestId('value-name').fill('total')
	await dialog.getByTestId('value-description').fill('The total paid')
	await dialog.getByTestId('value-name').blur()
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	const saved = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	expect(saved.draft.steps.find(s => s.type.startsWith('avenvail.ai.extract'))!.settings.fields).toEqual([{ key: 'total', label: 'total', type: 'text', description: 'The total paid' }])
	await expect(dialog.getByTestId('value-error')).toHaveCount(0)
})

test('configure: Switch cases route by value, renaming a branch keeps its connection, and the Test tab shows the match', async ({ page }) => {
	test.setTimeout(120_000)
	const run = Date.now().toString(36)
	const notes = `e2e-${run}-notes.txt`
	await signIn(page)
	await page.getByTestId('file-input').setInputFiles({ name: notes, mimeType: 'text/plain', buffer: Buffer.from('hello') })
	await expect(page.getByTestId('file-list').getByRole('button', { name: notes })).toBeVisible()

	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-switch` })
	const draft = (await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)).draft
	draft.steps = [
		{ id: 'route', type: 'avenvail.core.switch@1', settings: { value: { ref: 'trigger.file.extension' }, cases: [{ port: 'images', value: 'png' }, { port: 'notes', value: 'txt' }] } },
		...['p', 'n', 'd'].map((id, i) => ({ id, type: 'avenvail.core.set-values@1', settings: { values: [{ name: 'x', value: i }] } })),
	]
	draft.edges = [
		{ from: 'trigger', to: 'route' },
		{ from: 'route', port: 'images', to: 'p' },
		{ from: 'route', port: 'notes', to: 'n' },
		{ from: 'route', port: 'default', to: 'd' },
	]
	await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: draft })

	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('node-route').click()
	const inspector = page.getByTestId('inspector')
	await expect(inspector.getByTestId('summary-cases')).toContainText('images')
	await inspector.getByTestId('step-configure').click()
	const dialog = page.getByTestId('step-configure-dialog')
	await expect(dialog.getByTestId('step-description')).toHaveText('Route your workflow based on the value of an input.')
	await expect(dialog.getByTestId('switch-value')).toContainText('Choose the value that determines which branch runs.')
	await expect(dialog.getByTestId('case-explanation').first()).toContainText('Routes to images when')
	await expect(dialog.getByTestId('case-explanation').first()).toContainText('equals “png”.')
	await expect(dialog.getByTestId('branch-text-default')).toHaveText('Runs when none of the cases match.')

	await dialog.getByTestId('case-branch').first().fill('Pictures')
	await expect(dialog.getByTestId('case-explanation').first()).toContainText('Routes to pictures when')
	await page.keyboard.press('Tab')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await expect.poll(async () => (await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)).draft.edges).toContainEqual({ from: 'route', port: 'pictures', to: 'p' })
	await expect(dialog.getByTestId('branch-text-pictures')).toHaveText('When the value equals “png”.')

	await dialog.getByTestId('add-case').click()
	await dialog.getByTestId('case-branch').nth(2).fill('default')
	await page.keyboard.press('Tab')
	await expect(dialog.getByTestId('row-/cases-2')).toContainText('is used by the step itself.')
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await expect(dialog.getByTestId('setting-/cases/2/port')).toHaveAttribute('data-issue', 'error')
	await expect(dialog.getByTestId('row-/cases-2')).toContainText('is used by the step itself.')
	const a11y = await new AxeBuilder({ page }).include('[data-testid="step-configure-dialog"]').analyze()
	expect(a11y.violations.map(v => v.id)).toEqual([])
	await dialog.getByTestId('case-remove').nth(2).click()
	await expect(dialog.getByTestId('case-label')).toHaveCount(2)
	await dialog.getByTestId('configure-done').click()
	await expect(dialog).toBeHidden()
	await page.keyboard.press('Escape')

	await page.getByTestId('workflow-test').click()
	await page.getByTestId('test-file').click()
	await page.getByRole('combobox').last().fill(notes)
	await page.getByRole('option', { name: notes }).click()
	await page.getByTestId('test-start').click()
	await expect(page.getByTestId('test-status')).toContainText('Succeeded', { timeout: 20_000 })
	await page.getByTestId('node-route').click()
	await inspector.getByTestId('step-configure').click()
	await dialog.getByRole('tab', { name: 'Test' }).click()
	await expect(dialog.getByTestId('switch-evaluated')).toHaveText('“txt”')
	await expect(dialog.getByTestId('case-outcome')).toHaveText(['Not matched', 'Matched'])
	await expect(dialog.getByTestId('switch-test-branch')).toHaveText('notes')
})
