export interface FileItemsView {
	step: (id: string, key: string) => string | null
	find: (id: string) => HTMLElement | null
	reveal: (id: string) => Promise<HTMLElement | null>
}

/** The index an arrow key moves to in a grid of `count` items laid out in `columns` columns, or null at an edge. */
export function gridStep(index: number, key: string, columns: number, count: number) {
	if (index < 0 || index >= count) return null
	let next: number
	if (key === 'ArrowLeft') next = index - 1
	else if (key === 'ArrowRight') next = index + 1
	else if (key === 'ArrowUp') next = index - columns
	else if (key === 'ArrowDown') {
		if (Math.floor(index / columns) === Math.floor((count - 1) / columns)) return null
		next = Math.min(index + columns, count - 1)
	}
	else return null
	return next >= 0 && next < count ? next : null
}

/** Resolves with the element once `find` returns it, checking each frame for up to `frames` frames, or null. */
export async function waitForElement(find: () => HTMLElement | null, frames = 10) {
	for (let i = 0; ; i++) {
		const el = find()
		if (el || i >= frames) return el
		await new Promise(resolve => requestAnimationFrame(resolve))
	}
}

interface FileGridKeysOptions {
	workspace: Ref<HTMLElement | undefined>
	items: () => FileItemsView | null | undefined
	selection: ReturnType<typeof useFileSelection>
	checkMode: Ref<boolean>
	inspectorOpen: Ref<boolean>
	previewOpen: () => boolean
	openPreview: (id: string) => void
	confirmTrash: () => void
}

/** Mouse and keyboard selection in the file grid or list. */
export function useFileGridKeys(o: FileGridKeysOptions) {
	const { selection } = o
	let spaceDown = false
	let lastClick: { id: string, at: number } | null = null
	let focusing = 0
	let current: string | null = null

	function onItemClick(e: MouseEvent, f: FileItem) {
		if (spaceDown || e.detail > 1) return
		o.checkMode.value = false
		if (!e.shiftKey && !e.ctrlKey && !e.metaKey) o.inspectorOpen.value = true
		lastClick = { id: f.id, at: e.timeStamp }
		current = f.id
		focusing++
		selection.click(e, f.id)
	}

	function onDoubleClick(e: MouseEvent) {
		if (lastClick && e.timeStamp - lastClick.at < 800 && !e.shiftKey && !e.ctrlKey && !e.metaKey) o.openPreview(lastClick.id)
		lastClick = null
	}

	const checkShift = ref(false)
	function onCheck(id: string) {
		o.checkMode.value = true
		if (checkShift.value) selection.range(id, true)
		else selection.toggle(id)
		checkShift.value = false
	}

	function focusItem(el: HTMLElement | null) {
		el?.focus({ preventScroll: true })
		el?.scrollIntoView({ block: 'nearest' })
	}

	function onKeydown(e: KeyboardEvent) {
		const target = e.target as HTMLElement | null
		if (!target || e.defaultPrevented || o.previewOpen()) return
		if (target !== document.body && !o.workspace.value?.contains(target)) return
		if (target.closest('input, textarea, select, [contenteditable="true"], [role="menu"], [role="listbox"]')) return
		const mod = e.ctrlKey || e.metaKey
		if (mod && e.key.toLowerCase() === 'a') {
			selection.selectAll()
		}
		else if (e.key === 'Escape' && selection.size.value) {
			focusing++
			selection.clear()
		}
		else if (e.key === 'Delete' && selection.size.value) {
			o.confirmTrash()
		}
		else {
			const id = target.closest<HTMLElement>('[data-file-id]')?.dataset.fileId
				?? (target === document.body && e.key.startsWith('Arrow') && current && selection.has(current) ? current : null)
			if (!id) return
			current = id
			if (e.key === 'Enter') {
				o.openPreview(id)
			}
			else if (e.key === ' ') {
				spaceDown = true
				if (e.shiftKey) selection.range(id, true)
				else selection.toggle(id)
			}
			else if (e.key.startsWith('Arrow')) {
				const items = o.items()
				const nextId = items?.step(id, e.key)
				if (!items || !nextId) return
				current = nextId
				const ticket = ++focusing
				const shown = items.find(nextId)
				if (shown) focusItem(shown)
				else void items.reveal(nextId).then((el) => {
					if (ticket === focusing) focusItem(el)
				})
				if (e.shiftKey) selection.range(nextId, mod)
				else if (!mod) {
					selection.only(nextId)
					o.inspectorOpen.value = true
				}
			}
			else {
				return
			}
		}
		e.preventDefault()
	}

	function onKeyup(e: KeyboardEvent) {
		if (e.key === ' ') setTimeout(() => { spaceDown = false })
	}

	onMounted(() => {
		window.addEventListener('keydown', onKeydown)
		window.addEventListener('keyup', onKeyup)
	})
	onBeforeUnmount(() => {
		window.removeEventListener('keydown', onKeydown)
		window.removeEventListener('keyup', onKeyup)
	})

	return { onItemClick, onDoubleClick, onCheck, checkShift }
}
