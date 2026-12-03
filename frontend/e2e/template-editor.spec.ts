import { expect, test, type Locator, type Page } from '@playwright/test'
import { signIn } from './helpers'

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
  const origin = new URL(page.url()).origin
  const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
  expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
  return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { steps: { id: string, type: string, settings: Record<string, unknown> }[], edges: unknown[] } }

const mod = process.platform === 'darwin' ? 'Meta' : 'Control'

async function setup(page: Page, template: string, run: string) {
  await signIn(page)
  const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-template`, kind: 'library' })
  const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
  const draft = detail.draft
  draft.steps = [{ id: 'ping', type: 'avenvail.core.notify@1', settings: { text: { template } } }]
  draft.edges = [{ from: 'trigger', port: 'next', to: 'ping' }]
  await call(page, 'PUT', `/api/v1/workflows/${workflow.id}/draft`, { definition: draft })
  await page.goto(`/automations/${workflow.id}`)
  await page.getByTestId('node-ping').click()
  const field = page.getByTestId('inspector').getByTestId('setting-/text')
  const editor = field.getByTestId('value-template-visual')
  await expect(editor).toBeVisible()
  return { workflow, field, editor }
}

async function saved(page: Page, id: string) {
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
  const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${id}`)
  return (detail.draft.steps.find(s => s.id === 'ping')!.settings.text as { template: string }).template
}

async function focus(editor: Locator) {
  await editor.click()
  await editor.page().waitForTimeout(250)
}

async function caretAtEnd(editor: Locator) {
  await focus(editor)
  await press(editor.page(), `${mod}+End`)
}

async function press(page: Page, key: string, times = 1) {
  for (let i = 0; i < times; i++) {
    await page.keyboard.press(key)
    await page.waitForTimeout(40)
  }
}

test('template editor: tokens delete as a unit with Backspace and Delete', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, 'A {{ subject.name }}{{ subject.size }} B', run)
  const tokens = editor.getByTestId('merge-field')
  await expect(tokens).toHaveCount(2)
  await expect(tokens.nth(0)).toContainText('Name')

  await caretAtEnd(editor)
  await press(page, 'ArrowLeft', 2)
  await press(page, 'Backspace')
  await expect(tokens).toHaveCount(1)
  expect(await saved(page, workflow.id)).toBe('A {{ subject.name }} B')

  await press(page, 'Home')
  await press(page, 'ArrowRight')
  await press(page, 'ArrowRight')
  await press(page, 'Delete')
  await expect(tokens).toHaveCount(0)
  expect(await saved(page, workflow.id)).toBe('A  B')
})

test('template editor: one occurrence goes and the others stay', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, '{{ subject.name }} and {{ subject.name }} and {{ subject.name }}', run)
  const tokens = editor.getByTestId('merge-field')
  await expect(tokens).toHaveCount(3)
  await tokens.nth(1).hover()
  await tokens.nth(1).getByTestId('merge-field-x').click()
  await expect(tokens).toHaveCount(2)
  expect(await saved(page, workflow.id)).toBe('{{ subject.name }} and  and {{ subject.name }}')

  await tokens.nth(0).getByTestId('merge-field-label').click()
  const popover = page.getByTestId('merge-field-popover')
  await expect(popover.getByTestId('merge-field-expression')).toHaveText('{{ subject.name }}')
  await popover.getByTestId('merge-field-remove').click()
  await expect(tokens).toHaveCount(1)
  expect(await saved(page, workflow.id)).toBe(' and  and {{ subject.name }}')
})

test('template editor: inserting keeps the cursor and replaces a selection', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, field, editor } = await setup(page, 'Hello world', run)
  await focus(editor)
  await press(page, 'Home')
  await press(page, 'ArrowRight', 6)
  await field.getByTestId('template-insert').click()
  await page.getByTestId('value-search').fill('size')
  await page.getByTestId('value-tree').getByRole('option').first().click()
  await expect(editor).toBeFocused()
  await page.keyboard.type('!', { delay: 30 })
  expect(await saved(page, workflow.id)).toBe('Hello {{ subject.size }}!world')

  await press(page, 'End')
  await press(page, 'Shift+ArrowLeft', 5)
  await field.getByTestId('template-insert').click()
  await page.getByTestId('value-search').fill('extension')
  await page.getByTestId('value-tree').getByRole('option').first().click()
  expect(await saved(page, workflow.id)).toBe('Hello {{ subject.size }}!{{ subject.extension }}')
})

test('template editor: typing {{ opens a keyboard picker and }} closes an expression', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, '', run)
  await focus(editor)
  await page.keyboard.type('Got {{', { delay: 30 })
  const menu = page.getByRole('listbox')
  await expect(menu).toBeVisible()
  await page.keyboard.type('mimet', { delay: 30 })
  await press(page, 'Enter')
  await expect(menu).toHaveCount(0)
  await page.keyboard.type(' at {{ run.startedAt | date: \'yyyy\' }}', { delay: 30 })
  await expect(editor.getByTestId('merge-field')).toHaveCount(2)
  expect(await saved(page, workflow.id)).toBe('Got {{ subject.mimeType }} at {{ run.startedAt | date: \'yyyy\' }}')
  await expect(editor.getByTestId('merge-field').nth(1)).toContainText('date')
})

test('template editor: a selection with tokens can be replaced, cut, pasted, undone and redone', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, 'one {{ subject.name }} two\nthree', run)
  await focus(editor)
  await press(page, `${mod}+Home`)
  await press(page, 'ArrowRight', 4)
  await press(page, 'Shift+ArrowRight', 5)
  await press(page, `${mod}+X`)
  expect(await saved(page, workflow.id)).toBe('one \nthree')
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('{{ subject.name }} two')

  await page.waitForTimeout(600)
  await press(page, `${mod}+End`)
  await press(page, `${mod}+V`)
  await expect(editor.getByTestId('merge-field')).toHaveCount(1)
  expect(await saved(page, workflow.id)).toBe('one \nthree{{ subject.name }} two')

  await page.waitForTimeout(600)
  await press(page, `${mod}+Z`)
  await expect(editor.getByTestId('merge-field')).toHaveCount(0)
  expect(await saved(page, workflow.id)).toBe('one \nthree')
  await press(page, `${mod}+Z`)
  expect(await saved(page, workflow.id)).toBe('one {{ subject.name }} two\nthree')
  await press(page, `${mod}+Shift+Z`)
  expect(await saved(page, workflow.id)).toBe('one \nthree')

  await press(page, `${mod}+A`)
  await page.keyboard.type('fresh', { delay: 30 })
  expect(await saved(page, workflow.id)).toBe('fresh')
  await expect(page.getByTestId('node-ping')).toBeVisible()
})

test('template editor: copying keeps expressions and pasting text restores tokens', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, 'x {{ subject.name | upper }} y', run)
  await focus(editor)
  await press(page, `${mod}+A`)
  await press(page, `${mod}+C`)
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe('x {{ subject.name | upper }} y')

  await page.evaluate(() => navigator.clipboard.writeText('\n\nline {{ subject.size }}\n\n'))
  await press(page, `${mod}+End`)
  await press(page, `${mod}+V`)
  await expect(editor.getByTestId('merge-field')).toHaveCount(2)
  expect(await saved(page, workflow.id)).toBe('x {{ subject.name | upper }} y\n\nline {{ subject.size }}\n\n')
})

test('template editor: opening keeps unknown and broken expressions as they are', async ({ page }) => {
  const run = Date.now().toString(36)
  const template = '  {{ steps.gone.label }}\t{{subject.name|lower}} {{ nope here }} {{ subject.name | wat }}  \n\n {{ subject.size | default: \'0\' }}'
  const { workflow, editor } = await setup(page, template, run)
  const tokens = editor.getByTestId('merge-field')
  await expect(tokens).toHaveCount(5)
  await expect(tokens.nth(0)).toHaveAttribute('data-state', 'missing')
  await expect(tokens.nth(2)).toHaveAttribute('data-state', 'invalid')
  await expect(tokens.nth(3)).toHaveAttribute('data-state', 'invalid')

  await caretAtEnd(editor)
  await page.keyboard.type('!', { delay: 30 })
  expect(await saved(page, workflow.id)).toBe(`${template}!`)
  await press(page, 'Backspace')
  expect(await saved(page, workflow.id)).toBe(template)
})

test('template editor: canvas shortcuts leave the editor alone', async ({ page }) => {
  const run = Date.now().toString(36)
  const { workflow, editor } = await setup(page, 'abc', run)
  await caretAtEnd(editor)
  await press(page, 'Backspace')
  await press(page, 'Backspace')
  expect(await saved(page, workflow.id)).toBe('a')
  await expect(page.getByTestId('node-ping')).toBeVisible()

  await page.keyboard.type('{{', { delay: 30 })
  await expect(page.getByRole('listbox')).toBeVisible()
  await press(page, 'Escape')
  await expect(page.getByRole('listbox')).toHaveCount(0)
  await expect(page.getByTestId('node-ping')).toBeVisible()
  await expect(editor).toBeFocused()
})

test('template editor: single-line fields stay on one line', async ({ page }) => {
  const run = Date.now().toString(36)
  await signIn(page)
  const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-single`, kind: 'intake' })
  await page.goto(`/automations/${workflow.id}`)
  await page.getByTestId('node-save').click()
  await page.getByTestId('inspector').getByTestId('summary-edit-tags').click()
  const dialog = page.getByTestId('step-configure-dialog')
  await dialog.getByTestId('setting-/name').getByTestId('value-mode').click()
  await page.getByRole('menuitemcheckbox', { name: 'Template' }).click()
  await expect(dialog.getByTestId('setting-/name').getByTestId('value-mode')).toBeFocused()
  const editor = dialog.getByTestId('setting-/name').getByTestId('value-template-visual')
  await focus(editor)
  await page.keyboard.type('a', { delay: 30 })
  await press(page, 'Enter')
  await press(page, 'Shift+Enter')
  await page.keyboard.type('b', { delay: 30 })
  await page.evaluate(() => navigator.clipboard.writeText('c\nd'))
  await press(page, `${mod}+V`)
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
  const detail = await call<{ draft: { steps: { id: string, settings: Record<string, unknown> }[] } }>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
  expect(detail.draft.steps.find(s => s.id === 'save')!.settings.name).toEqual({ template: 'abc d' })
})
