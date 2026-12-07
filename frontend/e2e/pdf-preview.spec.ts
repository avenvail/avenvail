import { readFileSync } from 'node:fs'
import type { Locator, Page } from '@playwright/test'
import { expect, test } from './base'
import { signIn } from './helpers'

const fixture = (name: string) => readFileSync(new URL(`./fixtures/pdf/${name}`, import.meta.url))

async function upload(page: Page, file: string, name: string) {
	await page.getByTestId('file-input').setInputFiles([{ name, mimeType: 'application/pdf', buffer: fixture(file) }])
	await expect(page.getByTestId('file-list').getByText(name)).toBeVisible()
}

/** Whether a page canvas has dark pixels (text) and not just the white paper. */
async function hasInk(canvas: Locator) {
	return canvas.evaluate((el: HTMLCanvasElement) => {
		const { data } = el.getContext('2d')!.getImageData(0, 0, el.width, Math.floor(el.height / 4))
		for (let i = 0; i < data.length; i += 4) {
			if (data[i]! < 64 && data[i + 1]! < 64 && data[i + 2]! < 64) return true
		}
		return false
	})
}

test('a PDF gets a first-page thumbnail and opens in the PDF viewer', async ({ page }) => {
	const warnings: string[] = []
	page.on('console', (m) => {
		if (/fetch|font|wasm/i.test(m.text()) && /warn|error/i.test(`${m.type()} ${m.text()}`)) warnings.push(m.text())
	})
	const name = `e2e-${Date.now().toString(36)}-report.pdf`
	await signIn(page)
	await upload(page, 'two-pages.pdf', name)

	const card = page.getByTestId('file-card').filter({ hasText: name })
	await expect(card.locator('img')).toHaveAttribute('src', /\/thumbnail\?v=/)

	await page.getByTestId('file-list').getByRole('button', { name }).click()
	await page.getByTestId('file-detail').getByRole('button', { name: 'Open full-screen preview' }).click()

	const viewer = page.getByTestId('file-preview').getByTestId('pdf-viewer')
	await expect(viewer.getByTestId('pdf-page')).toHaveText('Page 1 of 2')
	const first = viewer.getByRole('img', { name: 'Page 1' }).locator('canvas')
	await expect(first).toBeVisible()
	await expect.poll(() => hasInk(first)).toBe(true)

	const zoom = await viewer.getByTestId('pdf-zoom').textContent()
	await viewer.getByRole('button', { name: 'Zoom in' }).click()
	await expect(viewer.getByTestId('pdf-zoom')).not.toHaveText(zoom!)

	await viewer.getByRole('img', { name: 'Page 2' }).scrollIntoViewIfNeeded()
	await expect(viewer.getByTestId('pdf-page')).toHaveText('Page 2 of 2')
	await expect(viewer.getByRole('img', { name: 'Page 2' }).locator('canvas')).toBeVisible()
	expect(warnings).toEqual([])
})

test('a password-protected PDF asks for its password', async ({ page }) => {
	const name = `e2e-${Date.now().toString(36)}-locked.pdf`
	await signIn(page)
	await upload(page, 'locked.pdf', name)

	await page.getByTestId('file-list').getByRole('button', { name }).click()
	await page.getByTestId('file-detail').getByRole('button', { name: 'Preview' }).click()

	const viewer = page.getByTestId('file-preview').getByTestId('pdf-viewer')
	const form = viewer.getByTestId('pdf-password')
	await expect(form.getByText('This PDF is password protected')).toBeVisible()
	await form.getByLabel('Password').fill('wrong')
	await form.getByRole('button', { name: 'Open' }).click()
	await expect(form.getByText('That password didn\'t work')).toBeVisible()
	await form.getByLabel('Password').fill('open sesame')
	await form.getByRole('button', { name: 'Open' }).click()
	await expect(viewer.getByTestId('pdf-page')).toHaveText('Page 1 of 2')
	await expect.poll(() => hasInk(viewer.getByRole('img', { name: 'Page 1' }).locator('canvas'))).toBe(true)
})

test('a PDF in Japanese loads its CMap from the dashboard build', async ({ page }) => {
	const name = `e2e-${Date.now().toString(36)}-japanese.pdf`
	await signIn(page)
	await upload(page, 'japanese.pdf', name)

	const cmap = page.waitForResponse(r => new URL(r.url()).pathname === '/pdfjs/cmaps/UniJIS-UCS2-H.bcmap')
	await page.getByTestId('file-list').getByRole('button', { name }).click()
	await page.getByTestId('file-detail').getByRole('button', { name: 'Open full-screen preview' }).click()

	expect((await cmap).status()).toBe(200)
	const viewer = page.getByTestId('file-preview').getByTestId('pdf-viewer')
	await expect(viewer.getByTestId('pdf-page')).toHaveText('Page 1 of 1')
	// The font isn't embedded, so how the glyphs look depends on the machine's fonts; the page only has to render.
	await expect(viewer.getByRole('img', { name: 'Page 1' }).locator('canvas')).toBeVisible()
	await expect(viewer.getByTestId('pdf-page-error')).toHaveCount(0)
})

test('the PDF viewer assets are served with their types', async ({ request }) => {
	for (const [path, type] of [
		['/pdfjs/cmaps/UniJIS-UCS2-H.bcmap', 'application/octet-stream'],
		['/pdfjs/iccs/CGATS001Compat-v2-micro.icc', 'application/vnd.iccprofile'],
		['/pdfjs/standard_fonts/FoxitSerif.pfb', 'application/octet-stream'],
		['/pdfjs/wasm/openjpeg.wasm', 'application/wasm'],
	]) {
		const response = await request.get(path!)
		expect(response.status(), path).toBe(200)
		expect(response.headers()['content-type'], path).toBe(type)
	}
})
