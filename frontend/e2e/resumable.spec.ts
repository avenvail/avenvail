import { randomBytes } from 'node:crypto'
import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

test('a large upload survives a dropped chunk and resumes', async ({ page }) => {
  await signIn(page)
  const info = await (await page.request.get('/api/v1/instance')).json() as { maxUploadBytes: number, uploadChunkBytes: number }
  test.skip(info.uploadChunkBytes * 2 >= info.maxUploadBytes, 'Run the server with Avenvail__ResumableUploads__ChunkBytes well under Avenvail__MaxUploadBytes for this test.')

  const name = `e2e-${Date.now().toString(36)}-resumable.bin`
  const body = randomBytes(info.uploadChunkBytes * 2 + 1234)
  let dropped = 0
  let patches = 0
  await page.route('**/api/v1/upload-sessions/*', async (route) => {
    if (route.request().method() !== 'PATCH') return route.continue()
    patches++
    if (route.request().headers()['upload-offset'] === String(info.uploadChunkBytes) && dropped === 0) {
      dropped++
      return route.abort('connectionreset')
    }
    return route.continue()
  })

  await page.getByTestId('file-input').setInputFiles({ name, mimeType: 'application/octet-stream', buffer: body })
  const queue = page.getByTestId('upload-queue')
  await expect(queue.getByText(name)).toBeVisible()
  await expect(queue.getByRole('button', { name: 'Open' })).toBeVisible({ timeout: 30_000 })
  expect(dropped).toBe(1)
  expect(patches).toBe(4)

  const files = await (await page.request.get(`/api/v1/files?q=${encodeURIComponent(name)}`)).json() as { items: { id: string, size: number }[] }
  expect(files.items).toHaveLength(1)
  expect(files.items[0]!.size).toBe(body.length)
  const content = await page.request.get(`/api/v1/files/${files.items[0]!.id}/content`)
  expect(Buffer.from(await content.body()).equals(body)).toBe(true)
  const open = await (await page.request.get('/api/v1/upload-sessions')).json() as { items: unknown[] }
  expect(open.items).toHaveLength(0)
})
