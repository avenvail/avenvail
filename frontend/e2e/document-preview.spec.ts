import { readFileSync } from 'node:fs'
import type { Page } from '@playwright/test'
import { expect, test } from './base'
import { signIn } from './helpers'

const docx = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'

async function upload(page: Page, name: string, mimeType: string, buffer: Buffer) {
	await page.getByTestId('file-input').setInputFiles([{ name, mimeType, buffer }])
	await expect(page.getByTestId('file-list').getByText(name)).toBeVisible()
}

test('a Word document shows its text in the grid and opens formatted', async ({ page }) => {
	const problems: string[] = []
	page.on('console', (m) => { if (m.type() === 'error') problems.push(m.text()) })
	const name = `e2e-${Date.now().toString(36)}-lease.docx`
	await signIn(page)
	await upload(page, name, docx, readFileSync(new URL('../test/fixtures/lease.docx', import.meta.url)))

	const card = page.getByTestId('file-card').filter({ hasText: name })
	await expect(card.getByTestId('text-thumb')).toContainText('Lease agreement')
	await expect(card.getByTestId('document-badge')).toBeVisible()

	await page.getByTestId('file-list').getByRole('button', { name }).click()
	const detail = page.getByTestId('file-detail')
	await expect(detail.getByTestId('document-text-preview')).toContainText('Rent is due on the')
	await detail.getByTestId('document-text-preview').click()

	const html = page.getByTestId('file-preview').getByTestId('document-html')
	await expect(html.getByRole('heading', { level: 1 })).toHaveText('Lease agreement')
	await expect(html.locator('strong')).toHaveText('first of the month')
	await expect(html.getByRole('cell', { name: 'January' })).toBeVisible()
	await expect(html.getByRole('link', { name: 'Full terms' })).toHaveAttribute('target', '_blank')
	await expect(html.getByRole('link', { name: 'Full terms' })).toHaveAttribute('href', 'https://example.com/lease')
	await expect(html.locator('script, [href^="javascript"]')).toHaveCount(0)
	expect(problems).toEqual([])
})

test('an RTF document opens as the text read from it', async ({ page }) => {
	const name = `e2e-${Date.now().toString(36)}-minutes.rtf`
	await signIn(page)
	await upload(page, name, 'application/rtf', Buffer.from('{\\rtf1\\ansi Minutes of the residents meeting\\par Bins go out on Tuesday}'))

	await page.getByTestId('file-list').getByRole('button', { name }).click()
	await expect(page.getByTestId('file-detail').getByTestId('document-text-preview')).toContainText('Minutes of the residents meeting')
	await page.getByTestId('file-detail').getByTestId('document-text-preview').click()

	const preview = page.getByTestId('file-preview')
	await expect(preview.getByTestId('document-text')).toContainText('Bins go out on Tuesday')
	await expect(preview.getByTestId('document-text-note')).toBeVisible()
})
