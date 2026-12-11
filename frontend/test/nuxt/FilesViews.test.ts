import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { FilesEmptyState, FilesFileGrid, FilesFileTable, FilesSubfolderGrid } from '#components'
import { flushPromises } from '@vue/test-utils'
import { file } from './helpers'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	vi.restoreAllMocks()
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

async function mount<T>(component: T, props: Record<string, unknown>) {
	const wrapper = await mountSuspended(component as Parameters<typeof mountSuspended>[0], { props, attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

const files = [file('a'), file('b', undefined, { folderId: 'sub', shareUrl: 'https://example.test/s/b' })]
const locations = new Map<string, FileLocation | null>([['a', null], ['b', { label: 'Sub', full: 'Files / Sub' }]])
function scroller() {
	const el = document.createElement('div')
	el.style.overflowY = 'auto'
	let top = 0
	Object.defineProperties(el, {
		clientHeight: { value: 800 },
		clientWidth: { value: 1000 },
		scrollHeight: { value: 100_000 },
		scrollTop: { get: () => top, set: (v: number) => { top = v } },
		scrollTo: { value: (o: ScrollToOptions) => {
			top = o.top ?? top
			requestAnimationFrame(() => el.dispatchEvent(new Event('scroll')))
		} },
	})
	document.body.appendChild(el)
	return el
}

const common = { files, locations, selectedId: null, fileMenu: () => [], get scroller() { return scroller() } }

describe('FilesFileGrid', () => {
	it('shows uploads in progress before the files, and marks selected files', async () => {
		const job = { id: 'j1', name: 'big.mov', size: 2048, progress: 0.5 } as unknown as UploadJob
		const wrapper = await mount(FilesFileGrid, { ...common, processing: [job], isSelected: (id: string) => id === 'b', multi: false })
		expect(wrapper.find('[data-testid="file-processing"]').attributes('aria-label')).toContain('big.mov')
		const cards = wrapper.findAll('[data-testid="file-card"]')
		expect(cards.map(c => c.attributes('data-file-id'))).toEqual(['a', 'b'])
		expect(cards.map(c => c.attributes('aria-pressed'))).toEqual(['false', 'true'])
		expect(wrapper.find('[data-testid="file-location"]').text()).toContain('Sub')
	})

	it('reports opening a file and a shift-checked file', async () => {
		const wrapper = await mount(FilesFileGrid, { ...common, processing: [], isSelected: () => false, multi: false })
		await wrapper.findAll('[data-testid="file-card"]')[1]!.trigger('click')
		expect(wrapper.emitted('open')![0]![1]).toMatchObject({ id: 'b' })

		const check = wrapper.findAll('[data-testid="file-check"]')[0]!
		await check.trigger('click', { shiftKey: true })
		expect(wrapper.emitted('check')).toEqual([['a', true]])
		await check.trigger('click')
		expect(wrapper.emitted('check')![1]).toEqual(['a', false])
	})
})

describe('FilesFileGrid in a large library', () => {
	it('shows no menu for a right-click on the grid itself', async () => {
		const wrapper = await mount(FilesFileGrid, { ...common, fileMenu: (f: FileItem) => [[{ label: `Menu for ${f.name}` }]], processing: [], isSelected: () => false, multi: false })
		await wrapper.find('[data-testid="file-list"]').element.parentElement!.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true }))
		await flushPromises()
		expect(document.querySelector('[role="menu"]')).toBeNull()
		await wrapper.find('[data-file-id="a"]').trigger('contextmenu')
		await flushPromises()
		expect(document.querySelector('[role="menu"]')?.textContent).toContain('Menu for a.txt')
	})

	it('renders only the cards near the viewport and moves keyboard focus through the whole list', async () => {
		const many = Array.from({ length: 300 }, (_, i) => file(`f${i}`))
		const wrapper = await mount(FilesFileGrid, { ...common, files: many, processing: [], isSelected: () => false, multi: false })
		const rendered = wrapper.findAll('[data-testid="file-card"]').length
		expect(rendered).toBeGreaterThan(0)
		expect(rendered).toBeLessThan(60)

		const grid = wrapper.vm as unknown as FileItemsView
		expect(grid.step('f0', 'ArrowUp')).toBeNull()
		expect(grid.step('f0', 'ArrowRight')).toBe('f1')
		expect(grid.step('f299', 'ArrowRight')).toBeNull()
		expect(grid.find('f0')?.dataset.fileId).toBe('f0')
		expect(grid.find('f299')).toBeNull()
	})

	it('reveals a card that is not rendered yet', async () => {
		const many = Array.from({ length: 300 }, (_, i) => file(`f${i}`))
		const wrapper = await mount(FilesFileGrid, { ...common, files: many, processing: [], isSelected: () => false, multi: false })
		const grid = wrapper.vm as unknown as FileItemsView
		expect(grid.find('f250')).toBeNull()
		expect((await grid.reveal('f250'))?.dataset.fileId).toBe('f250')
	})

	it('steps over uploads in progress, which sit before the files', async () => {
		const job = { id: 'j1', name: 'big.mov', size: 2048, progress: 0.5 } as unknown as UploadJob
		const wrapper = await mount(FilesFileGrid, { ...common, processing: [job], isSelected: () => false, multi: false })
		const grid = wrapper.vm as unknown as FileItemsView
		expect(grid.step('a', 'ArrowLeft')).toBeNull()
		expect(grid.step('a', 'ArrowRight')).toBe('b')
	})
})

describe('FilesFileTable', () => {
	it('keeps the spacers and rendered rows at the full list height below content above it', async () => {
		vi.spyOn(HTMLTableSectionElement.prototype, 'getBoundingClientRect').mockReturnValue(DOMRect.fromRect({ x: 0, y: 300, width: 1000, height: 0 }))
		const many = Array.from({ length: 300 }, (_, i) => file(`f${i}`))
		const wrapper = await mount(FilesFileTable, { ...common, files: many, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		await new Promise(resolve => requestAnimationFrame(resolve))
		await nextTick()
		const spacers = wrapper.findAll('tbody tr[aria-hidden="true"]').map(tr => Number.parseFloat((tr.element as HTMLElement).style.height))
		const rows = wrapper.findAll('tbody tr[data-index]').length
		expect(spacers.every(h => h > 0)).toBe(true)
		expect(spacers.reduce((a, b) => a + b, 0) + rows * 48).toBe(300 * 48)
	})

	it('reveals a row that is not rendered yet', async () => {
		vi.spyOn(HTMLTableRowElement.prototype, 'getBoundingClientRect').mockReturnValue(DOMRect.fromRect({ width: 1000, height: 48 }))
		vi.spyOn(HTMLTableRowElement.prototype, 'offsetHeight', 'get').mockReturnValue(48)
		const many = Array.from({ length: 300 }, (_, i) => file(`f${i}`))
		const wrapper = await mount(FilesFileTable, { ...common, files: many, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		const table = wrapper.vm as unknown as FileItemsView
		expect(table.find('f250')).toBeNull()
		expect((await table.reveal('f250'))?.dataset.fileId).toBe('f250')
	})

	it('opens the menu of the row under the pointer, and no menu elsewhere', async () => {
		const wrapper = await mount(FilesFileTable, { ...common, fileMenu: (f: FileItem) => [[{ label: `Menu for ${f.name}` }]], isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		await wrapper.find('thead').trigger('contextmenu')
		await flushPromises()
		expect(document.querySelector('[role="menu"]')).toBeNull()
		await wrapper.find('[data-menu-file="b"] td:nth-child(4)').trigger('contextmenu')
		await flushPromises()
		expect(document.querySelector('[role="menu"]')?.textContent).toContain('Menu for b.txt')
	})

	it('renders only the rows near the viewport of a long list', async () => {
		const many = Array.from({ length: 300 }, (_, i) => file(`f${i}`))
		const wrapper = await mount(FilesFileTable, { ...common, files: many, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		const rows = wrapper.findAll('tbody tr[data-index]').length
		expect(rows).toBeGreaterThan(10)
		expect(rows).toBeLessThan(60)
		const table = wrapper.vm as unknown as FileItemsView
		expect(table.step('f10', 'ArrowDown')).toBe('f11')
		expect(table.step('f10', 'ArrowUp')).toBe('f9')
		expect(table.step('f299', 'ArrowDown')).toBeNull()
		expect(table.find('f0')?.dataset.fileId).toBe('f0')
		expect(table.find('f299')).toBeNull()
	})

	it('shows the select-all box as checked, partly checked or empty', async () => {
		const none = await mount(FilesFileTable, { ...common, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		expect(none.find('button[data-testid="select-all"]').attributes('aria-checked')).toBe('false')
		const some = await mount(FilesFileTable, { ...common, isSelected: (id: string) => id === 'a', selectedCount: 1, showLocation: false, folderId: null })
		expect(some.find('button[data-testid="select-all"]').attributes('aria-checked')).toBe('mixed')
		const all = await mount(FilesFileTable, { ...common, isSelected: () => true, selectedCount: 2, showLocation: false, folderId: null })
		expect(all.find('button[data-testid="select-all"]').attributes('aria-checked')).toBe('true')

		await all.find('button[data-testid="select-all"]').trigger('click')
		expect(all.emitted('toggleAll')).toHaveLength(1)
	})

	it('shows where files are when some sit in other folders, or their type otherwise', async () => {
		const withLocation = await mount(FilesFileTable, { ...common, isSelected: () => false, selectedCount: 0, showLocation: true, folderId: null })
		expect(withLocation.text()).toContain('Sub')
		const withType = await mount(FilesFileTable, { ...common, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		expect(withType.text()).toContain('text/plain')
	})

	it('reports opening a row and a shift-checked row', async () => {
		const wrapper = await mount(FilesFileTable, { ...common, isSelected: () => false, selectedCount: 0, showLocation: false, folderId: null })
		await wrapper.findAll('tbody tr')[0]!.trigger('click')
		expect(wrapper.emitted('open')![0]![1]).toMatchObject({ id: 'a' })
		await wrapper.findAll('[data-testid="file-check"]')[1]!.trigger('click', { shiftKey: true })
		expect(wrapper.emitted('check')).toEqual([['b', true]])
	})
})

describe('FilesEmptyState', () => {
	it('offers clearing filters and searching subfolders when nothing matches in a folder', async () => {
		const wrapper = await mount(FilesEmptyState, { filtered: true, folderId: 'f1', includeSubfolders: false })
		expect(wrapper.find('[data-testid="no-matches"]').exists()).toBe(true)
		const buttons = wrapper.findAll('button')
		await buttons[0]!.trigger('click')
		await buttons[1]!.trigger('click')
		expect(wrapper.emitted('clearFilters')).toHaveLength(1)
		expect(wrapper.emitted('searchSubfolders')).toHaveLength(1)
	})

	it('offers an upload and a new folder in an empty folder', async () => {
		const wrapper = await mount(FilesEmptyState, { filtered: false, folderId: 'f1', includeSubfolders: false })
		expect(wrapper.find('[data-testid="folder-empty"]').exists()).toBe(true)
		const buttons = wrapper.findAll('button')
		await buttons[0]!.trigger('click')
		await buttons[1]!.trigger('click')
		expect(wrapper.emitted('upload')).toHaveLength(1)
		expect(wrapper.emitted('newFolder')).toEqual([['f1']])
	})

	it('points to upload client setup when the library is empty', async () => {
		const wrapper = await mount(FilesEmptyState, { filtered: false, folderId: null, includeSubfolders: false })
		expect(wrapper.find('a[href="/settings/clients"]').exists()).toBe(true)
	})
})

describe('FilesSubfolderGrid', () => {
	it('links each folder, highlights the drop target and reports drops', async () => {
		const folders = [{ id: 'f1', name: 'Screens', parentId: null, fileCount: 3 }, { id: 'f2', name: 'Docs', parentId: null, fileCount: 1 }] as Folder[]
		const wrapper = await mount(FilesSubfolderGrid, { folders, dropTarget: 'f2', folderMenu: () => [] })
		const items = wrapper.findAll('li')
		expect(items.map(i => i.find('a').attributes('href'))).toEqual(['/?folder=f1', '/?folder=f2'])
		expect(items[1]!.classes()).toContain('border-primary')

		await items[0]!.trigger('drop')
		expect(wrapper.emitted('drop')![0]![1]).toBe('f1')
	})
})
