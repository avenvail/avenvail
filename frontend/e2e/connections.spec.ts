import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { signIn } from './helpers'

async function axe(page: Page, label: string) {
  const { violations } = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
  expect(violations.map(v => `${v.id}: ${v.nodes.map(n => n.target.join(' ')).join(', ')}`), `${label} has accessibility violations`).toEqual([])
}

test('connections: add a webhook, keep its secret hidden and use it in a step', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  const name = `Hook ${run}`
  await signIn(page)

  await page.goto('/automations/connections')
  await page.getByTestId('connection-new').first().click()
  await expect(page.getByTestId('connection-service-picker')).toBeVisible()
  await axe(page, 'service picker')
  await page.getByTestId('connection-service-search').fill('webhook')
  await page.getByTestId('connection-service-avenvail.http.webhook').click()
  await expect(page.getByTestId('connection-name')).toHaveValue(/^Webhook/)
  await page.getByTestId('connection-name').fill(name)
  await page.getByTestId('connection-setting-url').locator('input').fill(`https://unreachable.invalid/hook/secret-${run}`)

  await page.getByTestId('connection-test').click()
  const result = page.getByTestId('connection-test-result')
  await expect(result).toBeVisible({ timeout: 20_000 })
  await expect(result.getByTestId('check-reachable')).toHaveAttribute('data-status', 'failed')
  await expect(page.getByTestId('connection-test-status')).toHaveText('Failed')
  await axe(page, 'connection form')

  await page.getByTestId('connection-save').click()
  await expect(page.getByTestId('connection-form')).toBeHidden()

  const row = page.getByTestId('connection-row').filter({ hasText: name })
  await expect(row).toBeVisible()
  await expect(row.getByTestId('connection-status')).toHaveText('Not tested')
  const listed = await (await page.request.get('/api/v1/connections')).text()
  expect(listed).not.toContain(`secret-${run}`)

  await row.getByTestId('connection-link').click()
  await expect(page.getByTestId('connection-detail')).toContainText('Webhook')
  await axe(page, 'connection detail')
  await page.getByTestId('connection-detail-edit').click()
  await expect(page.getByTestId('connection-setting-url').locator('input')).toHaveAttribute('placeholder', 'Saved. Leave empty to keep it.')
  await page.keyboard.press('Escape')

  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-name').fill(`e2e-${run}-hooks`)
  await page.getByTestId('workflow-create').click()
  await page.getByTestId('add-step').click()
  await page.getByPlaceholder('Search steps…').fill('webhook')
  await page.getByTestId('node-picker').getByRole('option').first().click()
  await expect(page.getByTestId('inspector').getByTestId('step-title')).toHaveText('Send webhook')
  await page.getByTestId('inspector').getByTestId('step-configure').click()
  const dialog = page.getByTestId('step-configure-dialog')

  await dialog.getByTestId('connection-picker').click()
  await page.getByRole('option', { name }).click()
  await expect(dialog.getByTestId('step-external')).toContainText('unreachable.invalid')
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
  await dialog.getByTestId('configure-done').click()
  await expect(page.getByTestId('inspector').getByTestId('summary-main')).toContainText(name)

  await page.getByTestId('workflow-test').click()
  await expect(page.getByRole('switch', { name: 'Allow outside changes' })).not.toBeChecked()
})

test('connections: going back keeps what was entered, and steps can add a connection in place', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  await signIn(page)

  await page.goto('/automations/connections')
  await page.getByTestId('connection-new').first().click()
  const logo = page.getByTestId('connection-service-avenvail.ai.openai-compatible:ollama').locator('.iconify').first()
  await expect.poll(() => logo.evaluate(e => getComputedStyle(e).maskImage)).toContain('url(')
  await page.getByTestId('connection-service-search').press('Enter')
  await expect(page.getByTestId('connection-setting-baseUrl').locator('input')).toHaveValue('http://localhost:11434/v1')
  await expect(page.getByTestId('connection-setting-apiKey')).toBeHidden()
  await page.getByTestId('connection-name').fill(`Kept ${run}`)
  await page.getByTestId('connection-back').click()
  await page.getByTestId('connection-service-avenvail.ai.openai-compatible:openai').click()
  await expect(page.getByTestId('connection-setting-baseUrl')).toBeHidden()
  await expect(page.getByTestId('connection-setup-link')).toHaveAttribute('href', 'https://platform.openai.com/api-keys')
  await expect(page.getByTestId('connection-disclosure')).toContainText('api.openai.com')
  await page.getByTestId('connection-back').click()
  await page.getByTestId('connection-service-avenvail.ai.openai-compatible:ollama').click()
  await expect(page.getByTestId('connection-name')).toHaveValue(`Kept ${run}`)
  await page.keyboard.press('Escape')

  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-name').fill(`e2e-${run}-in-place`)
  await page.getByTestId('workflow-create').click()
  await page.getByTestId('add-step').click()
  await page.getByPlaceholder('Search steps…').fill('webhook')
  await page.getByTestId('node-picker').getByRole('option').first().click()
  await page.getByTestId('inspector').getByTestId('step-configure').click()
  const dialog = page.getByTestId('step-configure-dialog')

  await expect(dialog.getByTestId('connection-create').or(dialog.getByTestId('connection-picker'))).toBeVisible()
  if (await dialog.getByTestId('connection-create').isVisible()) {
    await dialog.getByTestId('connection-create').click()
  }
  else {
    await dialog.getByTestId('connection-picker').click()
    await page.getByRole('option', { name: 'Create connection' }).click()
  }
  await expect(page.getByTestId('connection-form')).toBeVisible()
  await page.getByTestId('connection-name').fill(`In place ${run}`)
  await page.getByTestId('connection-setting-url').locator('input').fill(`https://unreachable.invalid/${run}`)
  await page.getByTestId('connection-save').click()
  await expect(page.getByTestId('connection-form')).toBeHidden()
  await expect(dialog.getByTestId('connection-picker')).toContainText(`In place ${run}`)
  await expect(dialog.getByTestId('step-title')).toHaveText('Send webhook')
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
})
