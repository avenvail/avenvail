import type { ContextMenuItem } from '@nuxt/ui'

/** One context menu for a whole file list: it shows the menu of the item marked data-menu-file under the pointer. */
export function useFileContextMenu(files: () => FileItem[], menu: (file: FileItem) => ContextMenuItem[][]) {
	const target = shallowRef<FileItem | null>(null)
	const items = computed(() => target.value ? menu(target.value) : [])

	function onContextMenu(e: MouseEvent) {
		const id = (e.target as HTMLElement | null)?.closest<HTMLElement>('[data-menu-file]')?.dataset.menuFile
		target.value = files().find(f => f.id === id) ?? null
		if (!target.value) e.stopPropagation()
	}

	return { items, onContextMenu }
}
