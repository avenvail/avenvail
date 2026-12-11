import { crc32, deflateSync } from 'node:zlib'
import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type TestInfo } from './base'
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

async function audit(page: Page, label: string, info: TestInfo) {
	await page.waitForLoadState('networkidle')
	await info.attach(label, { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' })
	const { violations } = await new AxeBuilder({ page })
		.withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
		.analyze()
	const summary = violations.map(v => `${v.id} (${v.impact}): ${v.nodes.map(n => n.target.join(' ')).join(', ')}`)
	expect(summary, `${label} has accessibility violations`).toEqual([])
}

async function addStep(page: Page, search: string) {
	const picker = page.getByTestId('node-picker')
	await page.getByPlaceholder('Search steps…').fill(search)
	await picker.getByRole('option').first().click()
	await expect(picker).toBeHidden()
}

test('automations: build, publish and run a workflow from the editor', async ({ page, browser }, info) => {
	test.setTimeout(120_000)
	const run = Date.now().toString(36)
	const name = `e2e-${run}-workflow`
	const wide = `e2e-${run}-wide.png`
	const small = `e2e-${run}-small.png`
	await signIn(page)
	for (const [file, width] of [[wide, 1200], [small, 40]] as const) {
		await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'image/png', buffer: png(width, 20) })
		await expect(page.getByTestId('file-list').getByRole('button', { name: file })).toBeVisible()
	}

	await page.goto('/automations')
	await page.getByTestId('workflow-new').first().click()
	await page.getByTestId('workflow-name').fill(name)
	await page.getByTestId('workflow-create').click()
	await expect(page.getByTestId('workflow-title')).toHaveText(name)
	await expect(page.getByTestId('draft-status')).toHaveText('Not published')

	await page.getByTestId('add-step').click()
	await addStep(page, 'condition')
	await expect(page.getByTestId('node-condition')).toBeVisible()
	await expect(page.getByTestId('node-condition').getByTestId('node-not-configured')).toBeVisible()
	await page.getByTestId('inspector').getByTestId('step-configure').click()
	const dialog = page.getByTestId('step-configure-dialog')
	await expect(dialog.getByTestId('setting-/rules/0/operator')).not.toHaveAttribute('data-issue', 'error')
	await dialog.getByTestId('configure-done').click()
	await page.getByTestId('workflow-publish').click()
	await expect(page.getByTestId('draft-status')).toHaveText('Not published')
	const problems = page.getByTestId('problem-list')
	await expect(problems).toBeVisible()
	await page.getByTestId('workflow-canvas').click({ position: { x: 400, y: 40 } })
	await expect(page.getByTestId('inspector')).toBeHidden()
	await problems.getByTestId('problem').filter({ hasText: 'Condition' }).first().click()
	await expect(dialog.getByTestId('step-title')).toHaveText('Condition')
	await expect(dialog.getByTestId('setting-/rules/0/operator')).toHaveAttribute('data-issue', 'error')

	const rule = dialog.getByTestId('row-/rules-0')
	await rule.getByTestId('value-ref').click()
	const tree = page.getByTestId('value-tree')
	await tree.getByRole('treeitem', { name: 'File', exact: true }).click()
	await expect(tree.getByRole('treeitem', { name: /Width/ })).toBeVisible()
	await tree.getByTestId('value-search').fill('width')
	await tree.getByRole('option').filter({ hasText: 'Trigger › File' }).click()
	await expect(rule.getByTestId('value-ref')).toContainText('Trigger › File › Width')
	await rule.getByTestId('setting-/rules/0/operator').getByRole('combobox').click()
	await expect(page.getByRole('option', { name: 'Contains' })).toHaveCount(0)
	await page.getByRole('option', { name: 'Greater than or equal to' }).click()
	await rule.getByTestId('setting-/rules/0/operand').locator('input').fill('1000')
	await rule.getByTestId('setting-/rules/0/operand').locator('input').blur()
	await expect(rule.getByTestId('rule-label')).toHaveText('File › Width is greater than or equal to 1000')
	await expect(dialog.getByTestId('branch-text-true')).toHaveText('Runs when File › Width is greater than or equal to 1000.')
	await expect(dialog.getByTestId('setting-/rules/0/operator')).not.toHaveAttribute('data-issue', 'error')
	await dialog.getByTestId('configure-done').click()
	await expect(page.getByTestId('inspector').getByTestId('summary-rules')).toContainText('File › Width is greater than or equal to 1000')
	await page.getByTestId('problems-toggle').click()
	await expect(problems).toHaveCount(0)

	await page.getByTestId('node-condition').click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'Add step after' }).hover()
	await page.getByRole('menuitem', { name: 'True' }).click()
	await addStep(page, 'rename')
	await page.getByTestId('setting-/name').getByTestId('value-mode').click()
	await page.getByRole('menuitemcheckbox', { name: 'Template' }).click()
	await page.getByTestId('value-template-visual').fill(`wide-${run}-{{ trigger.file.width }}`)
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')
	await expect(page.getByTestId('node-condition').getByTestId('node-summary')).toHaveText('File › Width is greater than or equal to 1000')
	await expect(page.getByTestId('node-rename').getByTestId('node-summary')).toHaveText(`To wide-${run}-{Width}`)

	await page.getByTestId('insert-condition-rename').click({ force: true })
	await addStep(page, 'add tags')
	await expect(page.getByTestId('node-add-tags')).toBeVisible()
	await page.getByTestId('undo').click()
	await expect(page.getByTestId('node-add-tags')).toHaveCount(0)
	await expect(page.locator('[data-testid="insert-condition-rename"]')).toHaveCount(1)
	await page.getByTestId('redo').click()
	await expect(page.getByTestId('node-add-tags')).toBeVisible()
	await page.keyboard.press('ControlOrMeta+z')
	await expect(page.getByTestId('node-add-tags')).toHaveCount(0)

	await page.getByTestId('node-rename').click()
	await page.getByTestId('add-after-rename-next').click()
	await expect(page.getByPlaceholder('Search steps…')).toBeFocused()
	await page.keyboard.type('halt')
	await expect(page.getByTestId('node-picker').getByRole('option').first()).toHaveAttribute('data-highlighted', '')
	await expect(page.getByTestId('node-picker').getByRole('option').first()).toContainText('Stop')
	await page.keyboard.press('Enter')
	await expect(page.getByTestId('node-stop')).toBeVisible()
	await page.getByTestId('undo').click()
	await expect(page.getByTestId('node-stop')).toHaveCount(0)
	await page.getByTestId('canvas-fit').click()
	await expect(page.getByTestId('save-state')).toHaveText('Draft saved')

	await page.getByTestId('workflow-test').click()
	await page.getByTestId('test-file').click()
	await page.getByRole('combobox').last().fill(wide)
	await page.getByRole('option', { name: wide }).click()
	await page.getByTestId('test-start').click()
	await expect(page.getByTestId('test-status')).toContainText('Succeeded', { timeout: 20_000 })
	await page.getByTestId('node-rename').click()
	await expect(page.getByTestId('step-test-result')).toContainText('Succeeded')
	await expect(page.getByTestId('output-name').getByTestId('output-test-value')).toContainText(`wide-${run}-1200.png`)
	await info.attach('editor test result', { body: await page.screenshot(), contentType: 'image/png' })
	const library = await page.request.get('/api/v1/files', { params: { q: wide } })
	expect((await library.json()).items.map((f: { name: string }) => f.name)).toContain(wide)
	await page.keyboard.press('Escape')

	await page.getByTestId('node-condition').click()
	await page.getByTestId('inspector').getByTestId('step-configure').click()
	await dialog.getByRole('tab', { name: 'Test' }).click()
	await expect(dialog.getByTestId('condition-result-0').getByTestId('condition-actual')).toHaveText('1200')
	await expect(dialog.getByTestId('condition-result-0').getByTestId('condition-outcome')).toHaveText('Met')
	await expect(dialog.getByTestId('condition-test-branch')).toHaveText('True')
	await dialog.getByTestId('configure-done').click()
	await expect(dialog).toBeHidden()
	await page.keyboard.press('Escape')

	await page.getByTestId('view-outline').click()
	const outline = page.getByTestId('workflow-outline')
	await expect(outline.getByTestId('outline-condition')).toContainText('When True')
	await expect(outline.getByTestId('outline-condition')).toContainText('Rename')
	for (const scheme of ['light', 'dark'] as const) {
		await page.emulateMedia({ colorScheme: scheme })
		await audit(page, `editor outline (${scheme})`, info)
	}
	await page.emulateMedia({ colorScheme: 'light' })
	await page.getByTestId('view-canvas').click()
	await page.keyboard.press('Escape')

	await page.getByRole('tab', { name: 'Settings' }).click()
	await expect(page.getByTestId('settings-name')).toHaveValue(name)
	await expect(page.getByTestId('settings-enabled')).toBeDisabled()
	await page.getByRole('tab', { name: 'Editor' }).click()

	await page.getByTestId('workflow-publish').click()
	await expect(page.getByTestId('draft-status')).toHaveText('Version 1')
	await page.getByTestId('workflow-enabled').click()
	await expect(page.getByTestId('workflow-enabled')).toBeChecked()
	const editorUrl = page.url()

	await page.goto('/')
	const list = page.getByTestId('file-list')
	await list.getByRole('button', { name: wide }).click()
	await list.getByRole('button', { name: small }).click({ modifiers: ['ControlOrMeta'] })
	await list.getByRole('button', { name: wide }).click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'Send to workflow' }).click()
	await page.getByRole('menuitem', { name }).click()
	await expect(page.getByText(`Started ${name} on 2 files`, { exact: true })).toBeVisible()
	await expect(async () => {
		await page.reload()
		await expect(list.getByRole('button', { name: `wide-${run}-1200.png` })).toBeVisible({ timeout: 2_000 })
	}).toPass({ timeout: 20_000 })

	await page.goto(`${editorUrl}?tab=runs`)
	await expect(page.getByTestId('run-row')).toHaveCount(3)
	await expect(page.getByTestId('run-row').filter({ hasText: 'Test' })).toHaveCount(1)
	await page.getByTestId('run-row').filter({ hasText: small }).getByRole('link').click()
	await expect(page.getByTestId('run-state')).toHaveText('Succeeded')
	await expect(page.getByTestId('run-step-rename')).toContainText('Skipped')

	for (const scheme of ['light', 'dark'] as const) {
		await page.emulateMedia({ colorScheme: scheme })
		await audit(page, `run page (${scheme})`, info)
		await page.goto('/automations')
		await expect(page.getByTestId('workflow-row').filter({ hasText: name })).toBeVisible()
		await audit(page, `automations (${scheme})`, info)
		await page.goBack()
	}

	const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, storageState: await page.context().storageState() })
	const narrow = await phone.newPage()
	for (const route of ['/automations', editorUrl]) {
		await narrow.goto(route)
		await narrow.waitForLoadState('networkidle')
		await info.attach(`${route} (390px)`, { body: await narrow.screenshot({ fullPage: true }), contentType: 'image/png' })
		const overflow = await narrow.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
		expect(overflow, `${route} scrolls horizontally at 390px`).toBeLessThanOrEqual(0)
	}
	await expect(narrow.getByTestId('workflow-outline')).toBeVisible()
	await phone.close()

	await page.goto(editorUrl)
	await page.getByTestId('workflow-more').click()
	await page.getByRole('menuitem', { name: 'Delete workflow' }).click()
	await page.getByTestId('delete-confirm').click()
	await expect(page).toHaveURL(/\/automations$/)
	await expect(page.getByTestId('workflow-row').filter({ hasText: name })).toHaveCount(0)
})
