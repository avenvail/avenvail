import { expect, test } from '@playwright/test'
import { signIn } from './helpers'

test('tags: add in the inspector, filter the list, rename, merge and delete', async ({ page }) => {
  const run = Date.now().toString(36)
  const file = `e2e-${run}-tagged.txt`
  const bug = `bug-${run}`
  const work = `work-${run}`
  await signIn(page)

  await page.getByTestId('file-input').setInputFiles({ name: file, mimeType: 'text/plain', buffer: Buffer.from('tag me\n') })
  const list = page.getByTestId('file-list')
  await list.getByRole('button', { name: file }).click()
  const detail = page.getByTestId('file-detail')
  const tags = detail.getByRole('combobox', { name: 'Tags' })
  for (const name of [bug, work]) {
    await tags.fill(name)
    await page.getByRole('option', { name: new RegExp(name) }).click()
    await expect(detail.getByText(name, { exact: true })).toBeVisible()
  }

  const other = `e2e-${run}-other.txt`
  await page.getByTestId('file-input').setInputFiles({ name: other, mimeType: 'text/plain', buffer: Buffer.from('other\n') })
  await list.getByRole('button', { name: other }).click()
  await expect(detail.getByRole('heading', { name: other })).toBeVisible()
  await expect(detail.getByText(bug, { exact: true })).toBeHidden()
  await tags.fill(work)
  await page.getByRole('option', { name: work, exact: true }).click()
  await expect(detail.getByText(work, { exact: true })).toBeVisible()
  await expect(detail.getByText(bug, { exact: true })).toBeHidden()

  await page.getByRole('button', { name: 'Close uploads' }).click()
  await page.getByRole('button', { name: 'List view' }).click()
  await list.getByRole('link', { name: bug }).click()
  await expect(page.getByTestId('folder-heading')).toHaveText('All files')
  await expect(page.getByRole('button', { name: `Remove filter Tag: ${bug}` })).toBeVisible()
  await expect(list.getByText(file)).toBeVisible()

  await page.goto('/settings/tags')
  const tagList = page.getByTestId('tag-list')
  await expect(tagList.getByText(work)).toBeVisible()
  await page.getByTestId('tag-list').getByRole('button', { name: `Actions for ${work}` }).click()
  await page.getByRole('menuitem', { name: 'Rename' }).click()
  const rename = page.getByRole('dialog', { name: `Rename “${work}”` })
  await rename.getByLabel('Name').fill(bug.toUpperCase())
  await rename.getByRole('button', { name: 'Rename', exact: true }).click()
  await expect(rename.getByText('A tag with that name already exists.')).toBeVisible()
  await rename.getByRole('button', { name: 'Merge instead' }).click()
  const merge = page.getByRole('dialog', { name: `Merge “${work}”` })
  await merge.getByRole('button', { name: 'Merge', exact: true }).click()
  await expect(page.getByText(`Merged “${work}” into “${bug}”`, { exact: true })).toBeVisible()
  await expect(tagList.getByText(work)).toBeHidden()

  await page.getByTestId('tag-list').getByRole('button', { name: `Actions for ${bug}` }).click()
  await page.getByRole('menuitem', { name: 'Delete' }).click()
  const del = page.getByRole('dialog', { name: `Delete “${bug}”?` })
  await expect(del.getByText('The tag is removed from 2 files. The files themselves are not changed.')).toBeVisible()
  await del.getByRole('button', { name: 'Delete tag' }).click()
  await expect(tagList.getByText(bug)).toBeHidden()

  await page.goto('/')
  await expect(page.getByTestId('file-list').getByText(file)).toBeVisible()
})
