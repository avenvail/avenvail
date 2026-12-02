import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { signIn } from './helpers'

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
  const origin = new URL(page.url()).origin
  const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Tessra-Request': '1' } })
  expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
  return (response.status() === 204 ? null : await response.json()) as T
}

interface Detail { draft: { steps: { id: string, settings: Record<string, unknown> }[] } }

test('inspector: Save file shows a summary and its editor keeps the saved form', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  await signIn(page)
  const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-inspector`, kind: 'intake' })
  await page.goto(`/automations/${workflow.id}`)
  await page.getByTestId('node-save').click()

  const inspector = page.getByTestId('inspector')
  await expect(inspector.getByTestId('step-title')).toHaveText('Save file')
  await expect(inspector.getByTestId('summary-tags')).toContainText('None')
  await expect(inspector.getByTestId('summary-sharing')).toContainText('Not shared')
  await expect(inspector.getByTestId('setting-/name')).toHaveCount(0)

  await inspector.getByTestId('summary-edit-tags').click()
  const dialog = page.getByTestId('step-configure-dialog')
  await expect(dialog).toBeVisible()
  await expect(dialog.getByTestId('setting-choices').getByRole('radio', { name: /The upload/ })).toBeChecked()
  await expect(dialog.getByTestId('setting-/folder').getByTestId('folder-picker')).toContainText('Keep the upload\'s folder')
  await expect(dialog.getByTestId('setting-/name').locator('input')).toHaveAttribute('placeholder', 'Keep the content\'s name')

  await dialog.getByTestId('section-tags').getByTestId('tags-editor').click()
  await page.keyboard.type(`new-${run}`)
  await page.getByRole('option', { name: new RegExp(`new-${run}`) }).first().click()
  await dialog.getByTestId('step-title').click()

  const sharing = dialog.getByTestId('section-sharing')
  await expect(sharing.getByTestId('setting-/shareExpiresIn')).toHaveCount(0)
  await sharing.getByTestId('setting-/share').getByRole('switch').click()
  await expect(sharing.getByTestId('setting-/shareExpiresIn')).toBeVisible()

  await dialog.getByTestId('setting-/name').getByTestId('value-mode').click()
  await page.getByRole('menuitemcheckbox', { name: 'Template' }).click()
  await expect(dialog.getByTestId('setting-/name').getByTestId('value-mode')).toBeFocused()
  const editor = dialog.getByTestId('value-template-visual')
  await editor.click()
  await page.keyboard.type('Shot ')
  await page.keyboard.type('{{')
  await page.getByTestId('value-search').fill('received')
  await page.getByTestId('value-tree').getByRole('option').first().click()
  await expect(editor.locator('[data-expr]')).toHaveText('Trigger › Content › Received')
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')

  const detail = await call<Detail>(page, 'GET', `/api/v1/workflows/${workflow.id}`)
  const settings = detail.draft.steps.find(s => s.id === 'save')!.settings
  expect(settings.name).toEqual({ template: 'Shot {{ trigger.content.receivedAt }}' })
  expect(settings.tagNames).toEqual([`new-${run}`])
  expect(settings.share).toBe(true)
  expect(settings.primary).toBe(true)

  await dialog.getByTestId('configure-done').click()
  await expect(dialog).toHaveCount(0)

  await page.reload()
  await page.getByTestId('node-save').click()
  await expect(inspector.getByTestId('summary-tags')).toContainText(`new-${run}`)
  await expect(inspector.getByTestId('summary-sharing')).toContainText('Create a share link')

  await inspector.getByTestId('section-outputs').getByTestId('section-toggle').click()
  await expect(inspector.getByTestId('output-file')).toContainText('Saved file')
  await expect(inspector.getByTestId('output-shareUrl')).toContainText('Share link')

  const results = await new AxeBuilder({ page }).include('[data-testid="inspector"]').analyze()
  expect(results.violations.map(v => `${v.id}: ${v.nodes.map(n => n.target).join(', ')}`)).toEqual([])
})

test('inspector: a problem in an expanded step opens its editor at the setting', async ({ page }) => {
  const run = Date.now().toString(36)
  await signIn(page)
  const workflow = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', { name: `e2e-${run}-reveal`, kind: 'intake' })
  await page.goto(`/automations/${workflow.id}`)
  await page.getByTestId('node-save').click()
  await page.getByTestId('inspector').getByTestId('step-configure').click()
  const dialog = page.getByTestId('step-configure-dialog')
  await dialog.getByTestId('section-fields').getByTestId('add-row').click()
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
  await dialog.getByTestId('configure-done').click()
  await expect(dialog).toHaveCount(0)
  await page.getByTestId('workflow-publish').click()
  await page.getByTestId('problem-list').getByTestId('problem').filter({ hasText: 'Save file' }).first().click()
  await expect(dialog.getByTestId('setting-/fields/0/field')).toBeVisible()
})
