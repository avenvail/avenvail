import type { ContextMenuItem } from '@nuxt/ui'

/** One context menu for a whole file list: it shows the menu of the item marked data-menu-file under the pointer, and stays out of the way elsewhere. */
export function useFileContextMenu(files: () => FileItem[], menu: (file: FileItem) => ContextMenuItem[][]) {
	const targetId = ref<string | null>(null)
	const target = computed(() => files().find(f => f.id === targetId.value) ?? null)
	const items = computed(() => target.value ? menu(target.value) : [])

	function pick(e: Event) {
		const id = (e.target as HTMLElement | null)?.closest<HTMLElement>('[data-menu-file]')?.dataset.menuFile
		targetId.value = id && files().some(f => f.id === id) ? id : null
		if (!targetId.value) e.stopImmediatePropagation()
	}

	function onContextMenu(e: MouseEvent) {
		pick(e)
	}

	function onPointerDown(e: PointerEvent) {
		if (e.pointerType !== 'mouse') pick(e)
	}

	return { items, onContextMenu, onPointerDown }
}
