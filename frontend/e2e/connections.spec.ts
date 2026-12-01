import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

test('connections: add a webhook, keep its secret hidden and use it in a step', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  const name = `Hook ${run}`
  await signIn(page)

  await page.goto('/automations?tab=connections')
  await page.getByTestId('connection-new').first().click()
  await page.getByTestId('connection-type').click()
  await page.getByRole('option', { name: /^Webhook/ }).click()
  await page.getByTestId('connection-name').fill(name)
  await page.getByTestId('connection-setting-url').locator('input').fill(`https://unreachable.invalid/hook/secret-${run}`)
  await page.getByTestId('connection-save').click()

  const result = page.getByTestId('connection-test-result')
  await expect(result).toBeVisible({ timeout: 20_000 })
  await expect(result.getByTestId('check-reachable')).toHaveAttribute('data-status', 'failed')
  await expect(page.getByTestId('connection-setting-url').locator('input')).toHaveAttribute('placeholder', 'Saved. Leave empty to keep it.')
  await page.keyboard.press('Escape')

  const row = page.getByTestId('connection-row').filter({ hasText: name })
  await expect(row).toBeVisible()
  await expect(row.getByTestId('connection-status')).toHaveText('Problems')
  const listed = await (await page.request.get('/api/v1/connections')).text()
  expect(listed).not.toContain(`secret-${run}`)

  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-name').fill(`e2e-${run}-hooks`)
  await page.getByTestId('workflow-create').click()
  await page.getByTestId('add-step').click()
  await page.getByPlaceholder('Search steps…').fill('webhook')
  await page.getByTestId('node-picker').getByRole('option').first().click()
  await expect(page.getByTestId('step-title')).toHaveText('Send webhook')

  await page.getByTestId('connection-picker').click()
  await page.getByRole('option', { name }).click()
  await expect(page.getByTestId('step-external')).toContainText('unreachable.invalid')
  await expect(page.getByTestId('save-state')).toHaveText('Draft saved')

  await page.getByTestId('workflow-test').click()
  await expect(page.getByRole('switch', { name: 'Allow outside changes' })).not.toBeChecked()
})
