import { expect, test, type Locator, type Page } from './base'
import { signIn } from './helpers'

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
	const origin = new URL(page.url()).origin
	const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
	expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
	return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { steps: { id: string, type: string, settings: Record<string, unknown> }[], edges: unknown[] } }

const mod = process.platform === 'darwin' ? 'Meta' : 'Control'

async function setup(page: Page, template: string) {
	const run = Date.now().toString(36)
	await signIn(page)
	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-format`, kind: 'library' })
	const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	const draft = detail.draft
	draft.steps = [{ id: 'ping', type: 'avenvail.core.notify@1', settings: { text: { template } } }]
	draft.edges = [{ from: 'trigger', port: 'next', to: 'ping' }]
	await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: draft })
	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('node-ping').click()
	const field = page.getByTestId('inspector').getByTestId('setting-/text')
	await expect(field.getByTestId('value-template-visual')).toBeVisible()
	return { workflow, field }
}

async function saved(page: Page, id: string) {
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${id}`)
	return (detail.draft.steps.find(s => s.id === 'ping')!.settings.text as { template: string }).template
}

async function press(page: Page, key: string, times = 1) {
	for (let i = 0; i < times; i++) {
		await page.keyboard.press(key)
		await page.waitForTimeout(40)
	}
}

async function expand(page: Page, field: Locator) {
	await field.getByTestId('template-expand').click()
	const dialog = page.getByTestId('template-expanded')
	await expect(dialog).toBeVisible()
	return dialog
}

test('formatted editor: the toolbar formats text, values insert at the cursor and Apply saves Markdown', async ({ page }) => {
	const { workflow, field } = await setup(page, '')
	await expect(field.getByTestId('value-template-visual')).toHaveAttribute('data-format', 'markdown')
	const dialog = await expand(page, field)
	const editor = dialog.getByTestId('value-template-visual')
	await editor.click()
	await expect(editor).toBeFocused()
	await page.keyboard.type('Hello world', { delay: 20 })
	await expect(editor).toHaveText('Hello world')
	await press(page, 'Shift+ArrowLeft', 5)
	const toolbar = dialog.getByTestId('template-toolbar')
	await toolbar.getByRole('button', { name: 'Bold' }).click()
	await expect(editor.locator('strong')).toHaveText('world')
	await expect(editor).toBeFocused()
	await press(page, 'End')
	await press(page, 'Enter')
	await expect(editor.locator('p')).toHaveCount(2)
	await toolbar.getByRole('button', { name: 'Bulleted list' }).click()
	await expect(editor.locator('li')).toHaveCount(1)
	await expect(editor).toBeFocused()
	await page.keyboard.type('size ', { delay: 20 })
	await expect(editor.locator('li')).toHaveText('size')
	await dialog.getByTestId('template-values').getByTestId('value-search').fill('size')
	await dialog.getByTestId('template-values').getByRole('option').first().click()
	await expect(dialog.getByTestId('template-length')).toContainText('of 4000 characters')
	await dialog.getByTestId('template-apply').click()
	await expect(dialog).toHaveCount(0)
	expect(await saved(page, workflow.id)).toBe('Hello **world**\n\n- size {{ subject.size }}')
	await expect(field.getByTestId('value-template-visual').locator('strong')).toHaveText('world')
})

test('formatted editor: selecting text inline shows a formatting bar and the source toggle shows the exact text', async ({ page }) => {
	const { workflow, field } = await setup(page, 'Plain *words* here')
	const editor = field.getByTestId('value-template-visual')
	await editor.click()
	await page.waitForTimeout(250)
	await press(page, 'End')
	await press(page, 'Shift+ArrowLeft', 4)
	const bubble = page.getByTestId('template-bubble')
	await expect(bubble).toBeVisible()
	await bubble.getByRole('button', { name: 'Bold' }).click()
	expect(await saved(page, workflow.id)).toBe('Plain *words* **here**')

	await field.getByTestId('template-source-toggle').click()
	await expect(field.getByTestId('value-template')).toHaveValue('Plain *words* **here**')
	await field.getByTestId('template-source-toggle').click()
	await expect(field.getByTestId('value-template-visual').locator('em')).toHaveText('words')
})

test('expanded editor: Cancel asks before discarding, and Markdown the visual editor cannot keep stays in source', async ({ page }) => {
	const template = 'Keep {{ subject.name }}'
	const { workflow, field } = await setup(page, template)
	let dialog = await expand(page, field)
	await dialog.getByTestId('value-template-visual').click()
	await page.waitForTimeout(250)
	await page.keyboard.type(' more', { delay: 20 })
	await dialog.getByTestId('template-cancel').click()
	await expect(dialog.getByTestId('template-discard')).toBeVisible()
	await dialog.getByTestId('template-discard').click()
	await expect(dialog).toHaveCount(0)
	expect(await saved(page, workflow.id)).toBe(template)

	dialog = await expand(page, field)
	await dialog.getByRole('tab', { name: 'Source' }).click()
	const table = '| a | b |\n| --- | --- |\n| {{ subject.name }} | 2 |'
	await dialog.getByTestId('template-source').fill(table)
	await dialog.getByRole('tab', { name: 'Visual' }).click()
	await expect(dialog.getByTestId('template-fit')).toBeVisible()
	await expect(dialog.getByTestId('template-source')).toBeVisible()
	await press(page, 'Escape')
	await expect(dialog.getByTestId('template-keep')).toBeVisible()
	await dialog.getByTestId('template-keep').click()
	await dialog.getByTestId('template-apply').click()
	expect(await saved(page, workflow.id)).toBe(table)
	await expect(field.getByTestId('value-template')).toHaveValue(table)
	await expect(field.getByTestId('template-fit')).toBeVisible()
})

test('links: unsafe addresses are refused and a value can be the address', async ({ page }) => {
	const { workflow, field } = await setup(page, 'Docs')
	const dialog = await expand(page, field)
	const editor = dialog.getByTestId('value-template-visual')
	await editor.click()
	await page.waitForTimeout(250)
	await press(page, `${mod}+A`)
	await dialog.getByTestId('template-toolbar').getByTestId('format-link').click()
	const popover = page.getByTestId('link-popover')
	await popover.getByTestId('link-href').fill('javascript:alert(1)')
	await expect(popover.getByTestId('link-apply')).toBeDisabled()
	await popover.getByTestId('link-href').fill('https://avenvail.dev')
	await popover.getByTestId('link-apply').click()
	await expect(editor.locator('a')).toHaveText('Docs')

	await editor.locator('a').click()
	await dialog.getByTestId('template-toolbar').getByTestId('format-link').click()
	await popover.getByTestId('link-value').click()
	await page.getByTestId('value-search').last().fill('name')
	await popover.getByRole('option').first().click()
	await expect(popover.getByTestId('link-href')).toHaveValue('{{ subject.name }}')
	await popover.getByTestId('link-apply').click()
	await dialog.getByTestId('template-apply').click()
	expect(await saved(page, workflow.id)).toBe('[Docs]({{ subject.name }})')
})

test('plain fallback: a connection without Markdown edits the message as plain text until Markdown is turned on', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	await signIn(page)
	const connection = await call<{ id: string, name: string }>(page, 'POST', '/api/v1/connections', {
		typeId: 'avenvail.notifications.ntfy',
		name: `ntfy ${run}`,
		settings: { url: 'https://ntfy.invalid', topic: `uploads-${run}`, markdown: false },
	})
	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-plain`, kind: 'library' })
	const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	detail.draft.steps = [{ id: 'ping', type: 'avenvail.core.notify@1', settings: { connection: { id: connection.id }, text: { template: '**Uploaded** {{ subject.name }}' } } }]
	detail.draft.edges = [{ from: 'trigger', port: 'next', to: 'ping' }]
	await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: detail.draft })

	await page.goto(`/automations/${workflow.id}`)
	await page.getByTestId('node-ping').click()
	const field = page.getByTestId('inspector').getByTestId('setting-/text')
	await expect(field.getByTestId('template-notice')).toContainText(`ntfy ${run} doesn't show Markdown`)
	await expect(field.getByTestId('value-template-visual')).toContainText('**Uploaded**')

	await call(page, 'PATCH', `/api/v1/connections/${connection.id}`, { settings: { url: 'https://ntfy.invalid', topic: `uploads-${run}`, markdown: true } })
	await page.reload()
	await expect(field.getByTestId('value-template-visual')).toBeVisible()
	await expect(field.getByTestId('template-notice')).toHaveCount(0)
	await expect(field.getByTestId('value-template-visual').locator('strong')).toHaveText('Uploaded')
})
