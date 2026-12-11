import { describe, expect, it, vi } from 'vitest'
import { file, withSetup } from './helpers'

describe('gridStep', () => {
	it('waits for an element to render', async () => {
		let el: HTMLElement | null = null
		setTimeout(() => { el = document.createElement('div') })
		expect(await waitForElement(() => el, 30)).toBe(el)
		expect(await waitForElement(() => null, 2)).toBeNull()
	})

	it('moves across rows with left and right and by a row with up and down', () => {
		expect(gridStep(4, 'ArrowLeft', 4, 10)).toBe(3)
		expect(gridStep(3, 'ArrowRight', 4, 10)).toBe(4)
		expect(gridStep(5, 'ArrowUp', 4, 10)).toBe(1)
		expect(gridStep(1, 'ArrowDown', 4, 10)).toBe(5)
	})

	it('stops at the edges and lands on the last item of a shorter last row', () => {
		expect(gridStep(0, 'ArrowLeft', 4, 10)).toBeNull()
		expect(gridStep(9, 'ArrowRight', 4, 10)).toBeNull()
		expect(gridStep(2, 'ArrowUp', 4, 10)).toBeNull()
		expect(gridStep(7, 'ArrowDown', 4, 10)).toBe(9)
		expect(gridStep(8, 'ArrowDown', 4, 10)).toBeNull()
		expect(gridStep(-1, 'ArrowDown', 4, 10)).toBeNull()
		expect(gridStep(1, 'Home', 4, 10)).toBeNull()
	})

	it('steps one at a time in a single column', () => {
		expect(gridStep(1, 'ArrowDown', 1, 3)).toBe(2)
		expect(gridStep(1, 'ArrowUp', 1, 3)).toBe(0)
		expect(gridStep(2, 'ArrowDown', 1, 3)).toBeNull()
	})
})

describe('useFileContextMenu', () => {
	it('shows the menu of the file under the pointer and lets the browser menu through elsewhere', async () => {
		const files = ref([file('a'), file('b')])
		const { result, unmount } = await withSetup(() => useFileContextMenu(() => files.value, f => [[{ label: f.name }]]))
		const card = document.createElement('div')
		card.dataset.menuFile = 'b'
		const inner = card.appendChild(document.createElement('span'))

		const onCard = new MouseEvent('contextmenu', { bubbles: true })
		const stop = vi.spyOn(onCard, 'stopImmediatePropagation')
		Object.defineProperty(onCard, 'target', { value: inner })
		result.onContextMenu(onCard)
		expect(result.items.value).toEqual([[{ label: 'b.txt' }]])
		expect(stop).not.toHaveBeenCalled()
		files.value = [file('a'), file('b', undefined, { name: 'renamed.txt' })]
		expect(result.items.value).toEqual([[{ label: 'renamed.txt' }]])

		const outside = new MouseEvent('contextmenu', { bubbles: true })
		Object.defineProperty(outside, 'target', { value: document.body })
		const stopOutside = vi.spyOn(outside, 'stopImmediatePropagation')
		result.onContextMenu(outside)
		expect(result.items.value).toEqual([])
		expect(stopOutside).toHaveBeenCalled()

		const touch = new PointerEvent('pointerdown', { bubbles: true, pointerType: 'touch' })
		Object.defineProperty(touch, 'target', { value: inner })
		result.onPointerDown(touch)
		expect(result.items.value).toEqual([[{ label: 'renamed.txt' }]])

		result.setOpen(true)
		expect(result.open.value).toBe(true)

		const touchOutside = new PointerEvent('pointerdown', { bubbles: true, pointerType: 'pen' })
		Object.defineProperty(touchOutside, 'target', { value: document.body })
		const stopTouch = vi.spyOn(touchOutside, 'stopImmediatePropagation')
		result.onPointerDown(touchOutside)
		expect(stopTouch).not.toHaveBeenCalled()
		result.setOpen(true)
		expect(result.open.value).toBe(false)

		const mouse = new PointerEvent('pointerdown', { bubbles: true, pointerType: 'mouse' })
		Object.defineProperty(mouse, 'target', { value: document.body })
		const stopMouse = vi.spyOn(mouse, 'stopImmediatePropagation')
		result.onPointerDown(mouse)
		expect(stopMouse).not.toHaveBeenCalled()
		unmount()
	})
})

describe('useFileGridKeys', () => {
	async function setup() {
		const ids = ['a', 'b', 'c']
		const selection = useFileSelection(() => ids)
		const inspectorOpen = ref(false)
		const items: FileItemsView = {
			step: (id, key) => gridStep(ids.indexOf(id), key, 1, ids.length) === null ? null : ids[gridStep(ids.indexOf(id), key, 1, ids.length)!]!,
			find: () => null,
			reveal: async () => null,
		}
		const { result, unmount } = await withSetup(() => useFileGridKeys({
			workspace: ref(document.createElement('div')),
			items: () => items,
			selection,
			checkMode: ref(false),
			inspectorOpen,
			previewOpen: () => false,
			openPreview: () => {},
			confirmTrash: () => {},
		}))
		const press = (key: string) => document.body.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }))
		return { result, unmount, selection, inspectorOpen, press }
	}

	it('moves on from the clicked file after its card lost focus, until the selection is cleared', async () => {
		const { result, unmount, selection, press } = await setup()
		result.onItemClick(new MouseEvent('click'), file('a'))
		expect([...selection.ids.value]).toEqual(['a'])
		press('ArrowDown')
		expect([...selection.ids.value]).toEqual(['b'])
		press('Escape')
		expect(selection.size.value).toBe(0)
		press('ArrowDown')
		expect(selection.size.value).toBe(0)
		unmount()
	})
})
