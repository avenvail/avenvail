import { expect, test } from './base'
import { openSection, signIn } from './helpers'

test('folders: create, upload into, move by dialog, trash and restore together', async ({ page, request }) => {
	const run = Date.now().toString(36)
	const parent = `e2e-${run}-project`
	const child = `e2e-${run}-assets`
	const file = `e2e-${run}-in-folder.txt`
	await signIn(page)

	await page.getByRole('button', { name: 'New folder' }).click()
	const create = page.getByRole('dialog', { name: 'New folder' })
	await create.getByLabel('Name').fill(parent)
	await create.getByRole('button', { name: 'Create' }).click()
	const folders = page.getByTestId('folder-list')
	await folders.getByRole('link', { name: parent }).click()
	await expect(page.getByTestId('breadcrumb').getByText(parent)).toBeVisible()
	await expect(page.getByText('This folder is empty')).toBeVisible()

	await page.getByRole('button', { name: 'New folder' }).first().click()
	await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(child)
	await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
	await expect(folders.getByRole('link', { name: child })).toBeVisible()

	await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'text/plain', buffer: Buffer.from('inside a folder\n') })
	const list = page.getByTestId('file-list')
	await list.getByRole('button', { name: file }).click()
	const detail = page.getByTestId('file-detail')
	await expect(detail.getByTestId('file-folder')).toHaveText(parent)
	await openSection(detail, 'shares')
	await detail.getByRole('button', { name: 'Create share link' }).click()
	await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
	await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
	const shareUrl = new URL((await detail.getByTestId('share-list').locator('code').first().textContent())!.trim())

	await page.getByTestId('breadcrumb').getByRole('link', { name: 'Files' }).click()
	await expect(page.getByTestId('breadcrumb')).toBeHidden()
	await expect(folders.getByRole('link', { name: parent })).toContainText('1 file')
	await page.getByTestId('folder-list').getByRole('button', { name: `Actions for ${parent}` }).click()
	await page.getByRole('menuitem', { name: 'Move' }).click()
	const move = page.getByRole('dialog', { name: 'Move to' })
	const destinations = move.getByTestId('move-destinations')
	await expect(destinations.getByRole('button', { name: new RegExp(`^${parent}`) })).toBeDisabled()
	await expect(destinations.getByRole('button', { name: new RegExp(`^${child}`) })).toBeDisabled()
	await expect(destinations.getByRole('button', { name: /^Files/ })).toBeDisabled()
	await page.keyboard.press('Escape')

	await folders.getByRole('link', { name: parent }).click()
	await list.getByRole('button', { name: file }).click()
	await detail.getByRole('button', { name: 'File actions' }).click()
	await page.getByRole('menuitem', { name: 'Move' }).click()
	await page.getByRole('dialog', { name: 'Move to' }).getByLabel('Search folders').fill(child)
	await page.getByRole('dialog', { name: 'Move to' }).getByTestId('move-destinations').getByRole('button', { name: new RegExp(`^${child}`) }).click()
	await expect(detail.getByTestId('file-folder')).toHaveText(`${parent} / ${child}`)
	await expect(list).toBeHidden()
	expect((await request.get(`${shareUrl.pathname}/raw`)).status()).toBe(200)

	await page.getByTestId('breadcrumb').getByRole('link', { name: 'Files' }).click()
	await page.getByTestId('folder-list').getByRole('button', { name: `Actions for ${parent}` }).click()
	await page.getByRole('menuitem', { name: 'Delete' }).click()
	await page.getByRole('dialog', { name: 'Move folder to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
	await expect(page.getByRole('dialog', { name: 'Move folder to trash?' })).toBeHidden()
	await expect(page.getByText('Folder moved to trash', { exact: true })).toBeVisible()
	await expect(folders.getByRole('link', { name: parent })).toBeHidden()
	expect((await request.get(`${shareUrl.pathname}/raw`)).status()).toBe(404)

	await page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Trash' }).click()
	const row = page.getByTestId('trash-items').getByRole('row').filter({ hasText: parent })
	await expect(row.getByText('1 file ·')).toBeVisible()
	await row.getByRole('button', { name: `Restore ${parent}` }).click()
	await page.getByRole('link', { name: 'Open' }).click()
	await expect(page.getByTestId('folder-list').getByRole('link', { name: child })).toBeVisible()
	await page.getByTestId('folder-list').getByRole('link', { name: child }).click()
	await expect(page.getByTestId('file-list').getByText(file)).toBeVisible()
})

test('folders page: the tree lists folders and creates top-level ones', async ({ page }) => {
	const name = `e2e-${Date.now().toString(36)}-tree`
	await signIn(page)

	const panel = page.getByTestId('folder-tree-panel')
	await panel.getByRole('button', { name: 'New top-level folder' }).click()
	const create = page.getByRole('dialog', { name: 'New folder' })
	await create.getByLabel('Name').fill(name)
	await create.getByRole('button', { name: 'Create' }).click()
	await expect(create).toBeHidden()
	const tree = panel.getByRole('tree', { name: 'Folders' })
	await expect(page.getByTestId('folder-list').getByRole('link', { name })).toBeVisible()
	await tree.getByRole('treeitem', { name }).click()
	await expect(page.getByTestId('breadcrumb').getByText(name)).toBeVisible()
	await expect(tree.getByRole('treeitem', { name })).toHaveAttribute('aria-selected', 'true')
	await expect(page.getByTestId('folder-heading')).toHaveText(name)

	await panel.getByRole('button', { name: 'All files' }).click()
	await expect(page.getByTestId('breadcrumb')).toBeHidden()
})

test('folders page: drag files and folders onto the tree', async ({ page }) => {
	const run = Date.now().toString(36)
	const target = `e2e-${run}-drop`
	const inner = `e2e-${run}-inner`
	const file = `e2e-${run}-dragged.txt`
	await signIn(page)

	for (const name of [target, inner]) {
		await page.getByRole('button', { name: 'New folder' }).click()
		await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(name)
		await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
		await expect(page.getByTestId('folder-list').getByRole('link', { name })).toBeVisible()
	}
	const other = `e2e-${run}-stays.txt`
	await page.getByTestId('file-input').setInputFiles({ name: other, mimeType: 'text/plain', buffer: Buffer.from('stay here\n') })
	const list = page.getByTestId('file-list')
	await expect(list.getByText(other)).toBeVisible()
	await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'text/plain', buffer: Buffer.from('drag me\n') })
	await expect(list.getByText(file)).toBeVisible()
	await list.getByRole('button', { name: file }).click()

	const panel = page.getByTestId('folder-tree-panel')
	const tree = panel.getByRole('tree', { name: 'Folders' })
	await list.getByText(file).dragTo(tree.getByRole('treeitem', { name: target }))
	await expect(page.getByText(`Moved to ${target}`, { exact: true })).toBeVisible()
	await expect(list.getByText(file)).toBeHidden()
	await list.getByRole('button', { name: other }).click({ modifiers: ['ControlOrMeta'] })
	await expect(page.getByTestId('bulk-bar')).toContainText('1 selected')
	await page.getByTestId('bulk-clear').click()

	await tree.getByRole('treeitem', { name: inner }).dragTo(tree.getByRole('treeitem', { name: target }))
	await expect(page.getByTestId('folder-list').getByRole('link', { name: inner })).toBeHidden()
	await tree.getByRole('treeitem', { name: target }).click()
	await expect(page.getByTestId('folder-list').getByRole('link', { name: inner })).toBeVisible()
	await expect(list.getByText(file)).toBeVisible()

	await list.getByText(file).dragTo(panel.getByRole('button', { name: 'All files' }))
	await expect(page.getByText('Moved to Files', { exact: true })).toBeVisible()
	await expect(list.getByText(file)).toBeHidden()
})

test('folders page: the tree opens in a panel on small screens', async ({ page }) => {
	await page.setViewportSize({ width: 390, height: 844 })
	await signIn(page)
	await expect(page.getByTestId('folder-tree-panel')).toBeHidden()
	await page.getByRole('button', { name: 'Show folders' }).click()
	const sheet = page.getByRole('dialog', { name: 'Folders' })
	await expect(sheet.getByRole('button', { name: 'All files' })).toBeVisible()
	await sheet.getByRole('button', { name: 'All files' }).click()
	await expect(sheet).toBeHidden()
})

test('folders page: the explorer collapses, resizes and creates subfolders from its menu', async ({ page }) => {
	const run = Date.now().toString(36)
	const parent = `e2e-${run}-menu`
	const child = `e2e-${run}-menu-child`
	await signIn(page)
	const panel = page.getByTestId('folder-tree-panel')

	await panel.getByRole('button', { name: 'New top-level folder' }).click()
	await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(parent)
	await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
	const tree = panel.getByRole('tree', { name: 'Folders' })
	await tree.getByRole('treeitem', { name: parent }).click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'New subfolder' }).click()
	await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(child)
	await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
	await tree.getByRole('treeitem', { name: parent }).click()
	await expect(page.getByTestId('folder-list').getByRole('link', { name: child })).toBeVisible()
	await expect(tree.getByRole('treeitem', { name: child })).toBeVisible()

	const parentRow = tree.getByRole('treeitem', { name: parent })
	await parentRow.locator('[data-folder-toggle]').first().click()
	await expect(tree.getByRole('treeitem', { name: child })).toBeHidden()
	await expect(parentRow).toHaveAttribute('aria-selected', 'true')
	await expect(page.getByTestId('folder-heading')).toHaveText(parent)
	await parentRow.locator('[data-folder-toggle]').first().click()
	await expect(tree.getByRole('treeitem', { name: child })).toBeVisible()

	await tree.getByRole('treeitem', { name: child }).hover()
	await tree.getByRole('button', { name: `Actions for ${child}` }).click()
	await expect(page.getByRole('menuitem', { name: 'Rename' })).toBeVisible()
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('folder-heading')).toHaveText(parent)

	const handle = page.getByRole('separator', { name: 'Resize folders panel' })
	const before = (await panel.boundingBox())!.width
	await handle.focus()
	await page.keyboard.press('ArrowRight')
	await page.keyboard.press('ArrowRight')
	expect((await panel.boundingBox())!.width).toBeGreaterThan(before)

	await page.getByRole('button', { name: 'Hide folders' }).click()
	await expect(panel).toBeHidden()
	await page.reload()
	await expect(panel).toBeHidden()
	await page.getByRole('button', { name: 'Show folders' }).click()
	await expect(panel).toBeVisible()
})
