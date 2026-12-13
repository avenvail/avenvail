import { expect, test } from './base'
import { openSection, signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }

test('fields and attachments: define a field, fill it in, view an attachment and find it by its text', async ({ page }) => {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const label = `Invoice ${run}`
	const name = `e2e-${run}-scan.txt`
	const word = `zebra${run}`
	await signIn(page)

	await page.goto('/settings/fields')
	await page.getByTestId('new-field').click()
	await page.getByTestId('field-label').fill(label)
	await page.getByRole('button', { name: 'Create field' }).click()
	await expect(page.getByTestId('field-list').getByText(label, { exact: true })).toBeVisible()

	const upload = await page.request.post('/api/v1/uploads', { headers, multipart: { file: { name, mimeType: 'text/plain', buffer: Buffer.from('scan\n') } } })
	expect(upload.status()).toBe(201)
	const id = (await upload.json()).id as string
	const attached = await page.request.post(`/api/v1/files/${id}/attachments`, { headers, data: { name: 'OCR text', text: `Total for the ${word} crossing` } })
	expect(attached.status()).toBe(201)

	await page.goto('/')
	await page.getByTestId('file-search').fill(word)
	const list = page.getByTestId('file-list')
	await expect(list.getByTestId('search-snippet')).toContainText(word)
	await list.getByRole('button', { name: new RegExp(name) }).click()

	const detail = page.getByTestId('file-detail')
	await openSection(detail, 'fields')
	await detail.getByTestId('add-field').click()
	await page.getByRole('menuitem', { name: label }).click()
	const input = detail.getByLabel(label, { exact: true })
	await input.fill('INV-42')
	await input.press('Enter')
	await expect.poll(async () => {
		const file = await (await page.request.get(`/api/v1/files/${id}`)).json() as { fields: { label: string, value: unknown }[] }
		return file.fields.find(f => f.label === label)?.value
	}).toBe('INV-42')

	await openSection(detail, 'attachments')
	await detail.getByTestId('file-attachments').getByRole('button', { name: /^OCR text/ }).click()
	await expect(page.getByTestId('attachment-content')).toHaveText(`Total for the ${word} crossing`)
})
