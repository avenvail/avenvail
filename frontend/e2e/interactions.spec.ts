import { expect, test, type Page } from '@playwright/test'
import { signIn } from './helpers'

async function folderWithFiles(page: Page, folder: string, files: { name: string, body: string }[]) {
  await signIn(page)
  await page.getByRole('button', { name: 'New folder' }).click()
  await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(folder)
  await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()
  await page.getByTestId('folder-list').getByRole('link', { name: folder }).click()
  await expect(page.getByTestId('folder-heading')).toHaveText(folder)
  await page.getByTestId('file-input').setInputFiles(files.map(f => ({ name: f.name, mimeType: 'text/plain', buffer: Buffer.from(f.body) })))
  for (const f of files) await expect(page.getByTestId('file-list').getByRole('button', { name: f.name })).toBeVisible()
}

const card = (page: Page, name: string) => page.getByTestId('file-list').getByRole('button', { name })
const check = (page: Page, name: string) => page.getByTestId('file-list').getByRole('checkbox', { name: `Select ${name}` })

test('multi-select keeps matching files across filters and sorts, and clears on navigation', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-select`
  const [a, b, c] = ['alpha', 'beta', 'alpha-2'].map(n => `e2e-${run}-${n}.txt`) as [string, string, string]
  await folderWithFiles(page, folder, [{ name: a, body: 'a\n' }, { name: b, body: 'b\n' }, { name: c, body: 'c\n' }])

  await card(page, a).click()
  await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(a)
  await card(page, c).click({ modifiers: ['ControlOrMeta'] })
  await expect(page.getByTestId('bulk-count')).toHaveText('2 selected')
  await expect(page.getByTestId('selection-summary')).toBeVisible()
  await check(page, b).check()
  await expect(page.getByTestId('bulk-count')).toHaveText('3 selected')
  await expect(page).not.toHaveURL(/file=/)

  await page.getByTestId('file-search').fill(`${run}-alpha`)
  await expect(card(page, b)).toBeHidden()
  await expect(page.getByTestId('bulk-count')).toHaveText('2 selected')

  await page.getByRole('combobox', { name: 'Sort' }).click()
  await page.getByRole('option', { name: 'Name (Z–A)' }).click()
  await expect(page.getByTestId('bulk-count')).toHaveText('2 selected')

  await page.getByTestId('file-search').fill('')
  await expect(card(page, b)).toBeVisible()
  await expect(check(page, b)).not.toBeChecked()
  await expect(check(page, a)).toBeChecked()

  await page.getByTestId('folder-heading').click()
  const summary = page.getByTestId('selection-summary')
  await expect(summary.getByRole('heading')).toHaveText('Selected files')
  await expect(page.getByTestId('summary-shared')).toHaveText(/^\d of 2 files shared$/)
  await summary.getByRole('button', { name: 'Close details' }).click()
  await expect(summary).toBeHidden()
  await expect(page.getByTestId('bulk-count')).toHaveText('2 selected')
  await card(page, b).click({ modifiers: ['ControlOrMeta'] })
  await card(page, a).click()
  await card(page, b).click({ modifiers: ['ControlOrMeta'] })
  await expect(summary).toBeVisible()
  await summary.getByRole('button', { name: `Remove ${b} from the selection` }).click()
  await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(a)

  await page.keyboard.press('Escape')
  await expect(page.getByTestId('bulk-bar')).toBeHidden()
  await card(page, b).click()
  await card(page, c).click({ modifiers: ['Shift'] })
  await expect(page.getByTestId('bulk-count')).toHaveText('3 selected')

  await page.getByTestId('breadcrumb').getByRole('link', { name: 'Files' }).click()
  await expect(page.getByTestId('bulk-bar')).toBeHidden()
  await expect(page.getByTestId('selection-summary')).toBeHidden()
  await expect(page.getByTestId('file-detail')).toBeHidden()
})

test('bulk tag, move, trash and undo act on the selected files only', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-bulk`
  const target = `e2e-${run}-target`
  const [a, b, keep] = ['one', 'two', 'keep'].map(n => `e2e-${run}-${n}.txt`) as [string, string, string]
  await folderWithFiles(page, folder, [{ name: a, body: '1\n' }, { name: b, body: '2\n' }, { name: keep, body: 'k\n' }])
  await page.getByRole('button', { name: 'New folder' }).click()
  await page.getByRole('dialog', { name: 'New folder' }).getByLabel('Name').fill(target)
  await page.getByRole('dialog', { name: 'New folder' }).getByRole('button', { name: 'Create' }).click()

  await check(page, a).check()
  await check(page, b).check()
  const tag = `bulk-${run}`
  await page.getByTestId('bulk-tag').click()
  await page.getByTestId('bulk-tag-menu').locator('input').fill(tag)
  await page.getByTestId('bulk-tag-menu').getByRole('option', { name: `Create tag “${tag}”` }).click()
  await expect(page.getByText(`Tagged ${tag}`, { exact: true })).toBeVisible()

  await page.getByRole('button', { name: 'List view' }).click()
  const rows = page.getByTestId('file-list')
  await expect(rows.getByRole('row', { name: new RegExp(a) })).toContainText(tag)
  await expect(rows.getByRole('row', { name: new RegExp(keep) })).not.toContainText(tag)
  await page.getByRole('button', { name: 'Grid view' }).click()

  await page.getByTestId('bulk-move').click()
  await page.getByRole('dialog', { name: 'Move to' }).getByTestId('move-destinations').getByRole('button', { name: new RegExp(`^${target}`) }).click()
  await expect(page.getByText(`Moved to ${target}`, { exact: true })).toBeVisible()
  await expect(card(page, a)).toBeHidden()
  await expect(card(page, keep)).toBeVisible()
  await expect(page.getByTestId('bulk-bar')).toBeHidden()

  await page.getByTestId('folder-list').getByRole('link', { name: target }).click()
  await check(page, a).check()
  await check(page, b).check()
  await page.keyboard.press('Delete')
  await page.getByTestId('bulk-trash-confirm').click()
  await expect(card(page, a)).toBeHidden()
  await page.getByRole('button', { name: 'Undo' }).click()
  await expect(card(page, a)).toBeVisible()
  await expect(card(page, b)).toBeVisible()
})

test('several selected files drag onto a folder in the tree together', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-drag`
  const [a, b] = ['x', 'y'].map(n => `e2e-${run}-${n}.txt`) as [string, string]
  await folderWithFiles(page, folder, [{ name: a, body: 'x\n' }, { name: b, body: 'y\n' }])

  await check(page, a).check()
  await check(page, b).check()
  await card(page, a).dragTo(page.getByTestId('folder-tree-root'))
  await expect(page.getByText('Moved to Files', { exact: true })).toBeVisible()
  await expect(card(page, a)).toBeHidden()
  await expect(card(page, b)).toBeHidden()
})

test('preview opens full screen, steps through files and shows text', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-preview`
  const [a, b] = ['first', 'second'].map(n => `e2e-${run}-${n}.txt`) as [string, string]
  await folderWithFiles(page, folder, [{ name: a, body: 'first file body\nline two\n' }, { name: b, body: 'second file body\n' }])

  await expect(card(page, a).getByTestId('text-thumb')).toContainText('first file body')

  await card(page, a).dblclick()
  const preview = page.getByTestId('file-preview')
  await expect(preview.getByTestId('preview-name')).toHaveText(a)
  await expect(preview.getByTestId('preview-text')).toContainText('line two')
  const forward = await preview.getByTestId('preview-next').isVisible()
  await preview.getByTestId(forward ? 'preview-next' : 'preview-previous').click()
  await expect(preview.getByTestId('preview-name')).toHaveText(b)
  await expect(preview.getByTestId('preview-position')).toBeVisible()
  await page.keyboard.press(forward ? 'ArrowLeft' : 'ArrowRight')
  await expect(preview.getByTestId('preview-name')).toHaveText(a)
  await page.keyboard.press(forward ? 'ArrowRight' : 'ArrowLeft')
  await expect(preview.getByTestId('preview-name')).toHaveText(b)

  await page.keyboard.press('Escape')
  await expect(preview).toBeHidden()
  await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(b)
})

test('trash restores and deletes several items at once', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-trashbulk`
  const [a, b] = ['p', 'q'].map(n => `e2e-${run}-${n}.txt`) as [string, string]
  await folderWithFiles(page, folder, [{ name: a, body: 'p\n' }, { name: b, body: 'q\n' }])
  await check(page, a).check()
  await check(page, b).check()
  await page.getByTestId('bulk-more').click()
  await page.getByRole('menuitem', { name: 'Delete 2 files' }).click()
  await page.getByTestId('bulk-trash-confirm').click()
  await expect(card(page, a)).toBeHidden()

  await page.goto('/trash')
  const items = page.getByTestId('trash-items')
  await items.getByRole('checkbox', { name: `Select ${a}` }).check()
  await items.getByRole('checkbox', { name: `Select ${b}` }).check()
  await page.getByTestId('bulk-restore').click()
  await expect(page.getByText('Restored 2 items', { exact: true })).toBeVisible()
  await expect(items.getByText(a)).toBeHidden()
  await expect(items.getByText(b)).toBeHidden()
})

test('selected files move into a new folder from the menu or the move dialog', async ({ page }) => {
  const run = Date.now().toString(36)
  const folder = `e2e-${run}-newdest`
  const [a, b, c] = ['m', 'n', 'o'].map(n => `e2e-${run}-${n}.txt`) as [string, string, string]
  await folderWithFiles(page, folder, [{ name: a, body: 'm\n' }, { name: b, body: 'n\n' }, { name: c, body: 'o\n' }])

  await check(page, a).check()
  await check(page, b).check()
  await page.getByTestId('bulk-more').click()
  await page.getByRole('menuitem', { name: 'Move to new folder…' }).click()
  const first = `e2e-${run}-made`
  const dialog = page.getByRole('dialog', { name: 'Move to new folder' })
  await dialog.getByLabel('Name').fill(first)
  await dialog.getByRole('button', { name: 'Create and move' }).click()
  await expect(page.getByText(`Moved to ${first}`, { exact: true })).toBeVisible()
  await expect(card(page, a)).toBeHidden()
  await expect(card(page, b)).toBeHidden()
  await expect(page.getByTestId('folder-list').getByRole('link', { name: first })).toBeVisible()

  const second = `e2e-${run}-typed`
  await check(page, c).check()
  await page.getByTestId('bulk-move').click()
  const move = page.getByRole('dialog', { name: 'Move to' })
  await move.getByRole('textbox').fill(second)
  await expect(move.getByTestId('move-create')).toContainText(`In ${folder}`)
  await move.getByRole('textbox').press('Enter')
  await expect(page.getByText(`Moved to ${second}`, { exact: true })).toBeVisible()
  await expect(card(page, c)).toBeHidden()
  await page.getByTestId('folder-list').getByRole('link', { name: second }).click()
  await expect(card(page, c)).toBeVisible()
})
