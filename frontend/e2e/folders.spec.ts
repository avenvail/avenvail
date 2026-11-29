import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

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

  await page.getByRole('button', { name: 'New folder' }).click()
  await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(child)
  await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
  await expect(folders.getByRole('link', { name: child })).toBeVisible()

  await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'text/plain', buffer: Buffer.from('inside a folder\n') })
  const list = page.getByTestId('file-list')
  await list.getByText(file).click()
  const detail = page.getByTestId('file-detail')
  await expect(detail.getByTestId('file-folder')).toHaveText(parent)
  await detail.getByRole('button', { name: 'New link' }).click()
  await page.getByRole('dialog', { name: 'Create share link' }).getByRole('button', { name: 'Create link' }).click()
  await page.getByRole('dialog', { name: 'Link created' }).getByRole('button', { name: 'Done' }).click()
  const shareUrl = new URL((await detail.getByTestId('share-list').locator('code').first().textContent())!.trim())

  await page.getByTestId('breadcrumb').getByRole('link', { name: 'Files' }).click()
  await expect(page.getByTestId('breadcrumb')).toBeHidden()
  await page.getByRole('button', { name: `Actions for ${parent}` }).click()
  await page.getByRole('menuitem', { name: 'Move' }).click()
  const move = page.getByRole('dialog', { name: 'Move to' })
  const destinations = move.getByTestId('move-destinations')
  await expect(destinations.getByRole('button', { name: new RegExp(`^${parent}`) })).toBeDisabled()
  await expect(destinations.getByRole('button', { name: new RegExp(`^${child}`) })).toBeDisabled()
  await expect(destinations.getByRole('button', { name: /^Files/ })).toBeDisabled()
  await page.keyboard.press('Escape')

  await folders.getByRole('link', { name: parent }).click()
  await list.getByText(file).click()
  await detail.getByRole('button', { name: 'Move' }).click()
  await page.getByRole('dialog', { name: 'Move to' }).getByLabel('Search folders').fill(child)
  await page.getByRole('dialog', { name: 'Move to' }).getByTestId('move-destinations').getByRole('button', { name: new RegExp(`^${child}`) }).click()
  await expect(detail.getByTestId('file-folder')).toHaveText(`${parent} / ${child}`)
  await expect(list).toBeHidden()
  expect((await request.get(`${shareUrl.pathname}/raw`)).status()).toBe(200)

  await page.getByTestId('breadcrumb').getByRole('link', { name: 'Files' }).click()
  await page.getByRole('button', { name: `Actions for ${parent}` }).click()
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

test('the sidebar lists folders', async ({ page }) => {
  const name = `e2e-${Date.now().toString(36)}-sidebar`
  await signIn(page)
  await page.getByRole('button', { name: 'New folder' }).click()
  await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(name)
  await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
  await expect(page.getByTestId('folder-list').getByRole('link', { name })).toBeVisible()

  const nav = page.getByRole('navigation', { name: 'Main' })
  await nav.getByRole('tree', { name: 'Folders' }).getByRole('treeitem', { name }).click()
  await expect(page.getByTestId('breadcrumb').getByText(name)).toBeVisible()
  await expect(nav.getByRole('link', { name: 'Storage' })).toBeVisible()
})

test('folders: sidebar always offers Create folder', async ({ page }) => {
  const name = `e2e-${Date.now().toString(36)}-sidebar`
  await signIn(page)

  const nav = page.getByRole('navigation', { name: 'Main' })
  await nav.getByRole('button', { name: 'Create folder' }).click()
  const create = page.getByRole('dialog', { name: 'New folder' })
  await create.getByLabel('Name').fill(name)
  await create.getByRole('button', { name: 'Create' }).click()
  await expect(create).toBeHidden()
  await expect(page.getByTestId('breadcrumb').getByText(name)).toBeVisible()
  await expect(nav.getByRole('treeitem', { name })).toHaveAttribute('aria-selected', 'true')
})

test('folders: drag files and folders onto the sidebar tree', async ({ page }) => {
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
  await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'text/plain', buffer: Buffer.from('drag me\n') })
  const list = page.getByTestId('file-list')
  await expect(list.getByText(file)).toBeVisible()

  const tree = page.getByRole('tree', { name: 'Folders' })
  await list.getByText(file).dragTo(tree.getByRole('treeitem', { name: target }))
  await expect(page.getByText(`Moved to ${target}`, { exact: true })).toBeVisible()
  await expect(list.getByText(file)).toBeHidden()

  await tree.getByRole('treeitem', { name: inner }).dragTo(tree.getByRole('treeitem', { name: target }))
  await expect(page.getByTestId('folder-list').getByRole('link', { name: inner })).toBeHidden()
  await tree.getByRole('treeitem', { name: target }).click()
  await expect(page.getByTestId('folder-list').getByRole('link', { name: inner })).toBeVisible()
  await expect(list.getByText(file)).toBeVisible()
})
