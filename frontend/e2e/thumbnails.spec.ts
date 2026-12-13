import { expect, test } from './base'

const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAEAAAAAwCAIAAAAuKetIAAAAQ0lEQVR42u3PQQkAAAgEsEtnMDMZ0Ap+hcEKLNXzWgQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQErhZfZ9EAhrelRAAAAABJRU5ErkJggg==', 'base64')

test('an uploaded image gets a thumbnail and its dimensions', async ({ page }) => {
	const name = `e2e-${Date.now().toString(36)}-blue.png`
	await page.goto('/')
	await page.getByTestId('file-input').setInputFiles([{ name, mimeType: 'image/png', buffer: png }])
	const list = page.getByTestId('file-list')
	await list.getByRole('button', { name }).click()
	const detail = page.getByTestId('file-detail')
	await detail.getByRole('tab', { name: 'Properties' }).click()
	await expect(detail.getByTestId('file-dimensions')).toHaveText('64 × 48', { timeout: 15_000 })
	await expect(detail.locator('img').first()).toHaveAttribute('src', /\/thumbnail\?v=/)
})
