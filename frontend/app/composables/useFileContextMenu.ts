import type { ContextMenuItem } from '@nuxt/ui'

/** One context menu for a whole file list: it shows the menu of the item marked data-menu-file under the pointer, and stays out of the way elsewhere. */
export function useFileContextMenu(files: () => FileItem[], menu: (file: FileItem) => ContextMenuItem[][]) {
	const targetId = ref<string | null>(null)
	const target = computed(() => files().find(f => f.id === targetId.value) ?? null)
	const items = computed(() => target.value ? menu(target.value) : [])
	const open = ref(false)

	function pick(e: Event) {
		const id = (e.target as HTMLElement | null)?.closest<HTMLElement>('[data-menu-file]')?.dataset.menuFile
		targetId.value = id && files().some(f => f.id === id) ? id : null
	}

	function onContextMenu(e: MouseEvent) {
		pick(e)
		if (!targetId.value) e.stopImmediatePropagation()
	}

	function onPointerDown(e: PointerEvent) {
		if (e.pointerType !== 'mouse') pick(e)
	}

	function setOpen(value: boolean) {
		open.value = value && !!target.value
	}

	return { items, open, setOpen, onContextMenu, onPointerDown }
}
