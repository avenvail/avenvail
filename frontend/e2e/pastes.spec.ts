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
	const editor = dialog.getByRole('textbox', { name: 'Text' })
	await expect(editor).toHaveText('echo "hello"')
	await expect(dialog.getByTestId('paste-language')).toHaveText('Shell')
	await expect(dialog.getByText('Detected')).toBeVisible()
	await editor.press('ControlOrMeta+End')
	await editor.pressSequentially('ls -la')
	await dialog.getByTestId('paste-name').fill(name)
	await dialog.getByRole('button', { name: 'Save paste' }).click()

	await expect(dialog).toBeHidden()
	await expect(page.getByText(`${name}.sh`).first()).toBeVisible()
})

test('choosing a language keeps it while typing', async ({ page }) => {
	await page.goto('/')
	await page.getByTestId('new-paste').click()
	const dialog = page.getByRole('dialog', { name: 'New paste' })
	await dialog.getByTestId('paste-language').click()
	await page.getByRole('option', { name: 'Markdown', exact: true }).click()
	await dialog.getByRole('textbox', { name: 'Text' }).pressSequentially('def main():\n')
	await page.waitForTimeout(500)
	await expect(dialog.getByTestId('paste-language')).toHaveText('Markdown')
	await expect(dialog.getByText('Detected')).toBeHidden()
})
