import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from './base'
import { signIn } from './helpers'

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
	const origin = new URL(page.url()).origin
	const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
	expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
	return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { trigger: unknown, steps: { id: string, type: string, settings: Record<string, unknown> }[], edges: { from: string, port: string, to: string }[] } }

test('step problems: a step\'s warning icon lists its warnings on hover and keyboard focus', async ({ page }) => {
	const run = Date.now().toString(36)
	await signIn(page)
	const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-warnings`, kind: 'intake' })
	const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
	const draft = detail.draft
	const save = draft.steps.find(s => s.type.startsWith('avenvail.core.save-file'))!
	draft.steps = [...draft.steps, { id: 'shrink', type: 'avenvail.images.resize@1', settings: { content: { ref: 'trigger.content' }, maxWidth: 50 } }]
	draft.edges = [...draft.edges, { from: save.id, port: 'next', to: 'shrink' }]
	await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: draft })

	await page.goto(`/automations/${workflow.id}`)
	const icon = page.getByTestId('node-shrink').getByTestId('step-problem-icon')
	await expect(icon).toHaveAccessibleName('1 warning')
	await expect(page.getByTestId(`node-${save.id}`).getByTestId('step-problem-icon')).toHaveCount(0)
	const axe = () => new AxeBuilder({ page }).include('[data-testid="node-shrink"]').include('[data-testid="step-problem-list"]').analyze()
	expect((await axe()).violations.map(v => v.id)).toEqual([])
	await icon.hover()
	await expect(page.getByTestId('step-problem-list')).toContainText('Nothing after this step uses its content')
	expect((await axe()).violations.map(v => v.id)).toEqual([])
	await page.mouse.move(0, 0)
	await expect(page.getByTestId('step-problem-list')).toBeHidden()

	await page.getByRole('button', { name: 'Outline' }).click()
	const row = page.getByTestId('outline-shrink')
	const select = row.getByTestId('outline-select')
	await select.focus()
	await page.keyboard.press('Tab')
	await expect(row.getByTestId('step-problem-icon')).toBeFocused()
	await expect(page.getByTestId('step-problem-list')).toContainText('Nothing after this step uses its content')
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('step-problem-list')).toBeHidden()
	await page.keyboard.press('Shift+Tab')
	await expect(select).toBeFocused()
	await page.keyboard.press('Enter')
	await expect(select).toHaveAttribute('aria-current', 'true')
})
