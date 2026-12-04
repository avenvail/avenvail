interface FileGridKeysOptions {
	workspace: Ref<HTMLElement | undefined>
	view: Ref<'grid' | 'list'>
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

	function onItemClick(e: MouseEvent, f: FileItem) {
		if (spaceDown || e.detail > 1) return
		o.checkMode.value = false
		if (!e.shiftKey && !e.ctrlKey && !e.metaKey) o.inspectorOpen.value = true
		lastClick = { id: f.id, at: e.timeStamp }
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

	function neighbour(from: HTMLElement, key: string) {
		const items = [...(o.workspace.value?.querySelectorAll<HTMLElement>('[data-file-id]') ?? [])]
		const i = items.indexOf(from)
		if (i < 0) return null
		if (o.view.value === 'list' || key === 'ArrowLeft' || key === 'ArrowRight') {
			return items[i + (key === 'ArrowLeft' || key === 'ArrowUp' ? -1 : 1)] ?? null
		}
		const box = from.getBoundingClientRect()
		const down = key === 'ArrowDown'
		const rows = items.filter((el) => {
			const top = el.getBoundingClientRect().top
			return down ? top > box.top + 4 : top < box.top - 4
		})
		if (!rows.length) return null
		const rowTop = rows.map(el => el.getBoundingClientRect().top).reduce((a, b) => down ? Math.min(a, b) : Math.max(a, b))
		const centre = box.left + box.width / 2
		return rows
			.filter(el => Math.abs(el.getBoundingClientRect().top - rowTop) < 4)
			.reduce((best, el) => {
				const d = (r: DOMRect) => Math.abs(r.left + r.width / 2 - centre)
				return d(el.getBoundingClientRect()) < d(best.getBoundingClientRect()) ? el : best
			})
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
			selection.clear()
		}
		else if (e.key === 'Delete' && selection.size.value) {
			o.confirmTrash()
		}
		else {
			const item = target.closest<HTMLElement>('[data-file-id]')
			const id = item?.dataset.fileId
			if (!item || !id) return
			if (e.key === 'Enter') {
				o.openPreview(id)
			}
			else if (e.key === ' ') {
				spaceDown = true
				if (e.shiftKey) selection.range(id, true)
				else selection.toggle(id)
			}
			else if (e.key.startsWith('Arrow')) {
				const next = neighbour(item, e.key)
				const nextId = next?.dataset.fileId
				if (!next || !nextId) return
				next.focus()
				next.scrollIntoView({ block: 'nearest' })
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
