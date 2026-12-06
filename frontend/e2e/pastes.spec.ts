import { expect, test } from './base'

test('pasted text opens a paste that saves as a file in the open folder', async ({ page }) => {
	await page.goto('/')
	await expect(page.getByTestId('new-paste')).toBeVisible()
	const name = `e2e-paste-${Date.now()}`
	await page.evaluate((text) => {
		const data = new DataTransfer()
		data.setData('text/plain', text)
		document.body.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true }))
	}, 'echo "hello"\n')

	const dialog = page.getByRole('dialog', { name: 'New paste' })
	await expect(dialog.getByTestId('paste-content')).toHaveValue('echo "hello"\n')
	await dialog.getByTestId('paste-name').fill(name)
	await dialog.getByTestId('paste-language').click()
	await page.getByRole('option', { name: 'Shell', exact: true }).click()
	await dialog.getByRole('button', { name: 'Save paste' }).click()

	await expect(dialog).toBeHidden()
	await expect(page.getByText(`${name}.sh`).first()).toBeVisible()
})
