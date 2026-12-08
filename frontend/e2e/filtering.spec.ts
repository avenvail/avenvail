import { expect, test, type APIRequestContext, type Page } from './base'
import { signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
const png = Buffer.from('89504e470d0a1a0a0000000d4948445200000001000000010806000000', 'hex')

async function folder(request: APIRequestContext, name: string, parentId: string | null = null) {
	const response = await request.post('/api/v1/folders', { headers, data: { name, parentId } })
	expect(response.status()).toBe(201)
	return (await response.json()).id as string
}

async function upload(request: APIRequestContext, name: string, folderId: string | null, tags: string[], body = png) {
	const response = await request.post(`/api/v1/uploads${folderId ? `?folderId=${folderId}` : ''}`, {
		headers,
		multipart: { file: { name, mimeType: 'application/octet-stream', buffer: body } },
	})
	expect(response.status()).toBe(201)
	const id = (await response.json()).id as string
	for (const tag of tags) expect((await request.post(`/api/v1/files/${id}/tags`, { headers, data: { name: tag } })).ok()).toBe(true)
	return id
}

async function tagId(request: APIRequestContext, name: string) {
	const items = (await (await request.get('/api/v1/tags')).json()).items as { id: string, name: string }[]
	return items.find(t => t.name === name)!.id
}

async function seed(page: Page) {
	const run = Date.now().toString(36) + Math.random().toString(36).slice(2, 6)
	const r = page.request
	const a = await folder(r, `A-${run}`)
	const b = await folder(r, `B-${run}`, a)
	const c = await folder(r, `C-${run}`, b)
	const d = await folder(r, `D-${run}`)
	const lol = `lol-${run}`
	const dev = `dev-${run}`
	const ids = {
		doc: await upload(r, `${run}-document.txt`, a, [], Buffer.from('notes\n')),
		one: await upload(r, `${run}-screenshot-1.png`, a, [lol]),
		two: await upload(r, `${run}-screenshot-2.png`, b, [lol, dev]),
		three: await upload(r, `${run}-screenshot-3.png`, c, [lol]),
		four: await upload(r, `${run}-screenshot-4.png`, d, [lol]),
	}
	return { run, a, b, c, d, lol, dev, lolId: await tagId(r, lol), devId: await tagId(r, dev), ids }
}

async function moveTo(page: Page, name: string) {
	const dialog = page.getByRole('dialog', { name: 'Move to' })
	await dialog.getByLabel('Search folders').fill(name)
	await dialog.getByTestId('move-destinations').getByRole('button', { name: new RegExp(`^${name}`) }).click()
	await expect(dialog).toBeHidden()
}

const names = (page: Page) => page.getByTestId('file-list').locator('li p[title], tbody td span[title]').allTextContents()

async function expectFiles(page: Page, run: string, expected: string[]) {
	await expect.poll(async () => (await names(page)).map(n => n.trim()).filter(n => n.startsWith(run)).sort())
		.toEqual(expected.map(n => `${run}-${n}`).sort())
}

test('folder filters search descendants, honor Include subfolders and never leave the folder', async ({ page }) => {
	await signIn(page)
	const s = await seed(page)

	await page.goto(`/?folder=${s.a}`)
	await expect(page.getByTestId('folder-heading')).toHaveText(`A-${s.run}`)
	await expect(page.getByTestId('result-count')).toHaveText('1 folder · 2 files')
	await expect(page.getByTestId('folder-list').getByText(`B-${s.run}`)).toBeVisible()
	await expectFiles(page, s.run, ['document.txt', 'screenshot-1.png'])
	await expect(page.getByRole('checkbox', { name: 'Include subfolders' })).toBeHidden()
	await expect(page.getByPlaceholder('Search this folder…')).toBeVisible()

	await page.getByTestId('filters-button').click()
	const builder = page.getByTestId('filter-builder')
	await builder.getByTestId('filter-property').click()
	await page.getByRole('option', { name: 'Tag' }).click()
	await builder.getByTestId('filter-value').click()
	await page.getByRole('option', { name: s.lol }).click()
	await page.keyboard.press('Escape')
	await page.keyboard.press('Escape')
	await expect(page.getByTestId('file-search')).toHaveValue(`tag:${s.lol}`)
	await expect(page).toHaveURL(new RegExp(`folder=${s.a}.*q=tag(:|%3A)${s.lol}`))
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])
	await expect(page.getByTestId('folder-list')).toBeHidden()
	await expect(page.getByTestId('folder-heading')).toHaveText(`A-${s.run}`)
	await expect(page.getByTestId('result-count')).toHaveText('3 matching files · Including subfolders')
	await expect(page.getByTestId('file-list').getByTestId('file-location').filter({ hasText: `B-${s.run} / C-${s.run}` })).toBeVisible()

	await page.getByRole('checkbox', { name: 'Include subfolders' }).click()
	await expect(page).toHaveURL(/recursive=false/)
	await expectFiles(page, s.run, ['screenshot-1.png'])
	await page.getByRole('checkbox', { name: 'Include subfolders' }).click()
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])

	await page.reload()
	await expect(page.getByTestId('folder-heading')).toHaveText(`A-${s.run}`)
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])

	await page.getByRole('button', { name: `Remove filter Tag: ${s.lol}` }).click()
	await expect(page).toHaveURL(new RegExp(`folder=${s.a}`))
	await expectFiles(page, s.run, ['document.txt', 'screenshot-1.png'])
	await expect(page.getByTestId('folder-list')).toBeVisible()

	await page.goBack()
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])
	await page.goForward()
	await expectFiles(page, s.run, ['document.txt', 'screenshot-1.png'])

	await page.getByTestId('file-search').fill('screenshot type:image')
	await expect(page).toHaveURL(/q=screenshot/)
	await expect(page.getByRole('button', { name: 'Edit filter Type: Images' })).toBeVisible()
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])
	await page.getByTestId('file-search').fill(`${s.run}-nothing`)
	await expect(page.getByTestId('no-matches')).toBeVisible()
	await expect(page.getByTestId('no-matches')).toContainText('No matching files')
	await page.getByTestId('no-matches').getByRole('button', { name: 'Clear filters' }).click()
	await expect(page.getByTestId('folder-heading')).toHaveText(`A-${s.run}`)
	await expectFiles(page, s.run, ['document.txt', 'screenshot-1.png'])
	await expect(page.getByTestId('file-search')).toHaveValue('')
	await expect(page).toHaveURL(new RegExp(`\\?folder=${s.a}$`))

	await page.goto(`/?folder=${s.a}&tag=${s.lolId}&q=screenshot`)
	await expect(page.getByTestId('file-search')).toHaveValue(`screenshot tag:${s.lol}`)
	await page.getByRole('tree', { name: 'Folders' }).getByRole('treeitem', { name: `D-${s.run}` }).click()
	await expect(page).toHaveURL(new RegExp(`\\?folder=${s.d}$`))
	await expect(page.getByTestId('file-search')).toHaveValue('')
	await expect(page.getByTestId('filter-bar')).toBeHidden()
})

test('All files lists the top level until a search or Include subfolders reaches into folders', async ({ page }) => {
	await signIn(page)
	const s = await seed(page)
	await upload(page.request, `${s.run}-top.txt`, null, [s.lol], Buffer.from('top\n'))

	await page.goto('/')
	await expect(page.getByTestId('folder-heading')).toHaveText('All files')
	await expect(page.getByTestId('folder-list').getByText(`A-${s.run}`)).toBeVisible()
	await expectFiles(page, s.run, ['top.txt'])
	await expect(page.getByTestId('filter-bar')).toBeHidden()

	await page.getByTestId('filters-button').click()
	await page.getByTestId('include-subfolders-option').click()
	await page.keyboard.press('Escape')
	await expect(page).toHaveURL(/recursive=true/)
	await expectFiles(page, s.run, ['document.txt', 'screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png', 'screenshot-4.png', 'top.txt'])
	await expect(page.getByTestId('folder-list')).toBeHidden()
	await expect(page.getByTestId('file-list').getByTestId('file-location').filter({ hasText: `A-${s.run} / B-${s.run} / C-${s.run}` })).toBeVisible()

	await page.getByTestId('filter-bar').getByRole('checkbox', { name: 'Include subfolders' }).click()
	await expect(page).not.toHaveURL(/recursive/)
	await expectFiles(page, s.run, ['top.txt'])
	await expect(page.getByTestId('folder-list')).toBeVisible()

	await page.getByTestId('file-search').fill(`tag:${s.lol}`)
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png', 'screenshot-4.png', 'top.txt'])
	await page.getByTestId('filter-bar').getByRole('checkbox', { name: 'Include subfolders' }).click()
	await expect(page).toHaveURL(/recursive=false/)
	await expectFiles(page, s.run, ['top.txt'])
})

test('tag matching, All files scope, sorting and view keep filters and selection', async ({ page }) => {
	await signIn(page)
	const s = await seed(page)

	await page.goto(`/?tag=${s.lolId}`)
	await expect(page.getByTestId('folder-heading')).toHaveText('All files')
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png', 'screenshot-4.png'])
	await expect(page.getByTestId('file-list').getByTestId('file-location').filter({ hasText: new RegExp(`^\\s*A-${s.run} / B-${s.run} ·`) })).toBeVisible()

	await page.goto(`/?folder=${s.a}&tag=${s.lolId}&tag=${s.devId}`)
	await expect(page.getByTestId('file-search')).toHaveValue(`tag:${s.lol} tag:${s.dev}`)
	await expectFiles(page, s.run, ['screenshot-2.png'])
	await page.getByTestId('file-search').fill(`tag:${s.lol},${s.dev}`)
	await expect(page).toHaveURL(new RegExp(`${s.lol}(,|%2C)${s.dev}`))
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])

	await page.getByTestId('file-list').getByRole('button', { name: `${s.run}-screenshot-3.png` }).click()
	await expect(page.getByTestId('file-detail')).toBeVisible()
	await page.getByRole('combobox', { name: 'Sort' }).click()
	await page.getByRole('option', { name: 'Name (Z–A)' }).click()
	await expect.poll(async () => (await names(page)).filter(n => n.startsWith(s.run)))
		.toEqual([`${s.run}-screenshot-3.png`, `${s.run}-screenshot-2.png`, `${s.run}-screenshot-1.png`])
	await page.getByRole('button', { name: 'List view' }).click()
	await expect(page.getByTestId('file-detail')).toBeVisible()
	await expect(page).toHaveURL(new RegExp(`q=.*file=${s.ids.three}|file=${s.ids.three}.*q=`))
	await expect(page.getByRole('columnheader', { name: 'Location' })).toBeVisible()
	await page.getByRole('button', { name: 'Grid view' }).click()

	await page.getByRole('checkbox', { name: 'Include subfolders' }).click()
	await expectFiles(page, s.run, ['screenshot-1.png'])
	await expect(page.getByTestId('file-detail').getByTestId('file-name')).toHaveText(`${s.run}-screenshot-3.png`)
	await expect(page.getByTestId('bulk-bar')).toBeHidden()
	await page.getByRole('combobox', { name: 'Sort' }).click()
	await page.getByRole('option', { name: 'Newest uploaded' }).click()
})

test('file changes re-check the active filters', async ({ page }) => {
	await signIn(page)
	const s = await seed(page)
	await page.goto(`/?folder=${s.a}&tag=${s.lolId}`)
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])
	const list = page.getByTestId('file-list')
	const detail = page.getByTestId('file-detail')

	await list.getByRole('button', { name: `${s.run}-screenshot-3.png` }).click()
	await detail.getByRole('button', { name: 'File actions' }).click()
	await page.getByRole('menuitem', { name: 'Move' }).click()
	await moveTo(page, `B-${s.run}`)
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png', 'screenshot-3.png'])
	await expect(list.getByTestId('file-location').filter({ hasText: `B-${s.run}` })).toHaveCount(2)

	await detail.getByRole('button', { name: 'File actions' }).click()
	await page.getByRole('menuitem', { name: 'Move' }).click()
	await moveTo(page, `D-${s.run}`)
	await expectFiles(page, s.run, ['screenshot-1.png', 'screenshot-2.png'])
	await expect(page.getByTestId('result-count')).toHaveText('2 matching files · Including subfolders')

	await list.getByRole('button', { name: `${s.run}-screenshot-2.png` }).click()
	await expect(detail.getByRole('heading', { name: `${s.run}-screenshot-2.png` })).toBeVisible()
	await detail.getByRole('combobox', { name: 'Tags' }).click()
	await page.keyboard.press('Backspace')
	await page.keyboard.press('Backspace')
	await page.keyboard.press('Escape')
	await expectFiles(page, s.run, ['screenshot-1.png'])

	await page.getByRole('button', { name: 'Close details' }).first().click()
	await page.getByTestId('file-input').setInputFiles({ name: `${s.run}-new.txt`, mimeType: 'text/plain', buffer: Buffer.from('new\n') })
	await expect(page.getByTestId('upload-queue').getByText(`${s.run}-new.txt`)).toBeVisible()
	await expect(page).toHaveURL(new RegExp(`q=tag(:|%3A)${s.lol}`))
	await expectFiles(page, s.run, ['screenshot-1.png'])

	await list.getByRole('button', { name: `${s.run}-screenshot-1.png` }).click({ button: 'right' })
	await expect(page.getByRole('menuitem', { name: 'Open containing folder' })).toBeHidden()
	await page.keyboard.press('Escape')
	await page.goto(`/?tag=${s.lolId}`)
	await list.getByRole('button', { name: `${s.run}-screenshot-1.png` }).click({ button: 'right' })
	await page.getByRole('menuitem', { name: 'Open containing folder' }).click()
	await expect(page).toHaveURL(new RegExp(`folder=${s.a}`))
	await expect(page.getByTestId('folder-heading')).toHaveText(`A-${s.run}`)
})

test('empty folder state, and deleting the open folder goes to its parent', async ({ page }) => {
	await signIn(page)
	const s = await seed(page)
	const empty = await folder(page.request, `E-${s.run}`, s.c)
	await page.goto(`/?folder=${empty}`)
	await expect(page.getByTestId('folder-empty')).toContainText('This folder is empty')
	await expect(page.getByTestId('folder-empty').getByRole('button', { name: 'New folder' })).toBeVisible()

	await page.getByTestId('folder-tree').getByRole('button', { name: `Actions for E-${s.run}` }).click({ force: true })
	await page.getByRole('menuitem', { name: 'Delete' }).click()
	await page.getByRole('dialog', { name: 'Move folder to trash?' }).getByRole('button', { name: 'Move to trash' }).click()
	await expect(page).toHaveURL(new RegExp(`\\?folder=${s.c}$`))
	await expect(page.getByTestId('folder-heading')).toHaveText(`C-${s.run}`)
})
