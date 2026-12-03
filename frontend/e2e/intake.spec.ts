import { crc32, deflateSync } from 'node:zlib'
import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { signIn } from './helpers'

function png(width: number, height: number) {
  const row = Buffer.concat([Buffer.from([0]), Buffer.alloc(width * 3, 0x80)])
  const chunk = (type: string, data: Buffer) => {
    const length = Buffer.alloc(4)
    length.writeUInt32BE(data.length)
    const crc = Buffer.alloc(4)
    crc.writeUInt32BE(crc32(Buffer.concat([Buffer.from(type), data])) >>> 0)
    return Buffer.concat([length, Buffer.from(type), data, crc])
  }
  const header = Buffer.alloc(13)
  header.writeUInt32BE(width, 0)
  header.writeUInt32BE(height, 4)
  header.set([8, 2, 0, 0, 0], 8)
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
    chunk('IHDR', header),
    chunk('IDAT', deflateSync(Buffer.concat(Array.from({ length: height }, () => row)))),
    chunk('IEND', Buffer.alloc(0)),
  ])
}

async function call<T>(page: Page, method: string, path: string, data?: unknown): Promise<T> {
  const origin = new URL(page.url()).origin
  const response = await page.request.fetch(path, { method, data, headers: { 'Origin': origin, 'X-Avenvail-Request': '1' } })
  expect(response.ok(), `${method} ${path}: ${response.status()} ${await response.text()}`).toBeTruthy()
  return (response.status() === 204 ? null : await response.json()) as T
}

test('automations: an intake workflow is created from the list and failed uploads can be released from quarantine', async ({ page }, info) => {
  test.setTimeout(120_000)
  const run = Date.now().toString(36)
  await signIn(page)

  await page.goto('/automations')
  await page.getByTestId('workflow-new').first().click()
  await page.getByTestId('workflow-name').fill(`e2e-${run}-intake`)
  await page.getByTestId('workflow-kind').getByText('Upload intake').click()
  await page.getByTestId('workflow-create').click()
  await expect(page.getByTestId('workflow-title')).toHaveText(`e2e-${run}-intake`)
  await expect(page.getByTestId('node-save')).toBeVisible()

  const token = await call<{ id: string, token: string }>(page, 'POST', '/api/v1/tokens', { name: `e2e-${run}`, scopes: ['upload:create', 'shares:create'] })
  const created = await call<{ id: string }>(page, 'POST', '/api/v1/workflows', {
    name: `e2e-${run}-big-only`,
    kind: 'intake',
    definition: {
      schemaVersion: 1,
      kind: 'intake',
      trigger: { type: 'avenvail.core.file-received@1', settings: { mimeTypes: ['image/*'], tokens: [token.id] } },
      steps: [
        { id: 'big', type: 'avenvail.core.condition@1', settings: { rules: [{ value: { ref: 'trigger.content.width' }, operator: 'gte', operand: 1000 }] } },
        { id: 'save', type: 'avenvail.core.save-file@1', settings: { content: { ref: 'trigger.content' }, primary: true } },
      ],
      edges: [{ from: 'trigger', to: 'big' }, { from: 'big', port: 'true', to: 'save' }],
    },
  })
  await call(page, 'POST', `/api/v1/workflows/${created.id}/publish`)
  await call(page, 'POST', `/api/v1/workflows/${created.id}/enable`)

  await page.goto('/settings/tokens')
  await page.getByTestId(`token-intake-${token.id}`).click()
  await page.getByRole('dialog').getByText('A specific workflow', { exact: true }).click()
  await page.getByRole('combobox').filter({ hasText: 'Choose an intake workflow' }).click()
  await page.getByRole('option', { name: `e2e-${run}-big-only` }).click()
  await page.getByRole('button', { name: 'Save', exact: true }).click()
  await expect(page.getByText('Saved upload intake', { exact: true })).toBeVisible()

  const live = page.waitForResponse(r => r.url().includes('/api/v1/events') && r.status() === 200)
  await page.goto('/automations/quarantine')
  await live
  const name = `e2e-${run}-small.png`
  const upload = await page.request.post('/api/v1/uploads', {
    headers: { Authorization: `Bearer ${token.token}` },
    multipart: { file: { name, mimeType: 'image/png', buffer: png(20, 20) } },
  })
  expect(upload.status()).toBe(201)
  const body = await upload.json() as { url: string, state: string }
  expect(body.state).toBe('pending')

  const row = page.getByTestId('quarantine-row').filter({ hasText: name })
  await expect(row).toBeVisible({ timeout: 30_000 })
  await expect(row).toContainText(`e2e-${run}-big-only`)
  expect((await page.request.get(body.url)).status()).toBe(404)

  await page.waitForLoadState('networkidle')
  await info.attach('quarantine', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' })
  const { violations } = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze()
  expect(violations.map(v => v.id)).toEqual([])

  await row.getByTestId('quarantine-release').click()
  await page.getByTestId('quarantine-confirm').click()
  await expect(row).toHaveCount(0)
  expect((await page.request.get(body.url)).status()).toBe(200)

  await call(page, 'POST', `/api/v1/workflows/${created.id}/disable`, { cancelRuns: false })
})
