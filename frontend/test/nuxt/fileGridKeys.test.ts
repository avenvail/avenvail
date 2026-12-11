import { describe, expect, it, vi } from 'vitest'
import { file, withSetup } from './helpers'

describe('gridStep', () => {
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
		const files = [file('a'), file('b')]
		const { result, unmount } = await withSetup(() => useFileContextMenu(() => files, f => [[{ label: f.name }]]))
		const card = document.createElement('div')
		card.dataset.menuFile = 'b'
		const inner = card.appendChild(document.createElement('span'))

		const onCard = new MouseEvent('contextmenu', { bubbles: true })
		const stop = vi.spyOn(onCard, 'stopPropagation')
		Object.defineProperty(onCard, 'target', { value: inner })
		result.onContextMenu(onCard)
		expect(result.items.value).toEqual([[{ label: 'b.txt' }]])
		expect(stop).not.toHaveBeenCalled()

		const outside = new MouseEvent('contextmenu', { bubbles: true })
		Object.defineProperty(outside, 'target', { value: document.body })
		const stopOutside = vi.spyOn(outside, 'stopPropagation')
		result.onContextMenu(outside)
		expect(result.items.value).toEqual([])
		expect(stopOutside).toHaveBeenCalled()
		unmount()
	})
})
