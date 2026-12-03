import AxeBuilder from '@axe-core/playwright'
import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

test('workflow templates: add one as a draft, download it and import it again', async ({ page }) => {
  test.setTimeout(90_000)
  const run = Date.now().toString(36)
  await signIn(page)
  const response = await page.request.post('/api/v1/connections', {
    headers,
    data: { typeId: 'avenvail.ai.openai-compatible', presetId: 'openai', name: `Local ${run}`, settings: { baseUrl: 'https://ai.invalid/v1', apiKey: 'not-a-key' } },
  })
  expect(response.status(), await response.text()).toBe(201)
  const connection = await response.json() as { id: string }

  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-start').getByRole('tab', { name: 'From a template' }).click()
  const list = page.getByTestId('template-list')
  await expect(list).toContainText('Sort, name and tag screenshots')
  await list.getByText('Extract receipt details').click()
  await expect(page.getByTestId('workflow-name')).toHaveValue('Extract receipt details')
  await page.getByTestId('workflow-name').fill(`e2e-${run}-receipts`)
  await expect(page.getByTestId('template-resource-receipts')).toContainText('Receipts')
  await page.getByTestId('template-resource-ai').getByTestId('connection-picker').click()
  await page.getByRole('option', { name: `Local ${run}` }).click()
  const { violations } = await new AxeBuilder({ page }).include('[role="dialog"]').withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
  expect(violations.map(v => `${v.id}: ${v.nodes.map(n => n.target.join(' ')).join(', ')}`)).toEqual([])
  await page.getByTestId('workflow-create').click()

  await expect(page).toHaveURL(/\/automations\/[0-9a-f-]{36}/)
  await expect(page.getByText('Is this a receipt, invoice or order confirmation?').first()).toBeVisible()
  const id = page.url().split('/').pop()!.split('?')[0]!
  const detail = await (await page.request.get(`/api/v1/workflows/${id}`)).json() as { workflow: { publishedRevision: number | null }, draft: unknown }
  expect(detail.workflow.publishedRevision).toBeNull()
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
  expect(text).not.toContain(connection.id)

  await page.goto('/automations')
  await page.getByTestId('template-file').setInputFiles({ name: 'receipts.json', mimeType: 'application/json', buffer: Buffer.from(text) })
  await expect(page.getByTestId('template-list')).toContainText(`e2e-${run}-receipts`)
  await expect(page.getByTestId('workflow-name')).toHaveValue(`e2e-${run}-receipts`)
  await page.getByTestId('workflow-name').fill(`e2e-${run}-imported`)
  await expect(page.getByTestId('template-resource-receipts')).toContainText('Receipts')
  await page.getByTestId('workflow-create').click()
  await expect(page).toHaveURL(/\/automations\/[0-9a-f-]{36}/)
  await expect(page.getByText(`e2e-${run}-imported`).first()).toBeVisible()
})
