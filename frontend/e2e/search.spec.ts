import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

const headers = { 'X-Tessra-Request': '1', 'Origin': new URL(process.env.TESSRA_E2E_URL ?? 'http://localhost:8080').origin }

test('search finds words across tags, fields and attachments and keeps the folder', async ({ page }) => {
  const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
  const r = page.request
  await signIn(page)

  const folderId = (await (await r.post('/api/v1/folders', { headers, data: { name: `Search-${run}` } })).json()).id as string
  const upload = await r.post(`/api/v1/uploads?folderId=${folderId}`, { headers, multipart: { file: { name: `${run}-photo.txt`, mimeType: 'text/plain', buffer: Buffer.from('x\n') } } })
  expect(upload.status()).toBe(201)
  const id = (await upload.json()).id as string
  const field = await r.post('/api/v1/fields', { headers, data: { label: `Alt ${run}`, type: 'long-text' } })
  expect(field.status()).toBe(201)
  const fieldId = (await field.json()).id as string
  expect((await r.put(`/api/v1/files/${id}/fields/${fieldId}`, { headers, data: { value: `heron${run} in the reeds` } })).ok()).toBe(true)
  expect((await r.post(`/api/v1/files/${id}/tags`, { headers, data: { name: `pond${run}` } })).ok()).toBe(true)

  await page.goto(`/?folder=${folderId}`)
  const search = page.getByTestId('file-search')
  await search.fill(`pond${run} heron${run}`)
  await expect(page).toHaveURL(new RegExp(`folder=${folderId}`))
  const list = page.getByTestId('file-list')
  await expect(list.getByText(`${run}-photo.txt`)).toBeVisible()
  await expect(list.getByTestId('search-snippet')).toHaveAttribute('title', new RegExp(`heron${run}`))

  await search.fill('')
  await expect(page).not.toHaveURL(/[?&]q=/)
  await expect(page).toHaveURL(new RegExp(`folder=${folderId}`))
  await expect(list.getByText(`${run}-photo.txt`)).toBeVisible()
})
