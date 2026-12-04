const explorerMin = 180
const explorerMax = 420

function useMinWidth(px: number) {
	const matches = ref(false)
	let query: MediaQueryList | undefined
	const update = () => { matches.value = !!query?.matches }
	onMounted(() => {
		query = window.matchMedia(`(min-width: ${px}px)`)
		update()
		query.addEventListener('change', update)
	})
	onBeforeUnmount(() => query?.removeEventListener('change', update))
	return matches
}

/** The files page's breakpoints, folder explorer, scrollbar gutter and grid or list view. */
export function useFilesLayout(workspace: Ref<HTMLElement | undefined>) {
	const view = ref<'grid' | 'list'>(readStored('avenvail.files.view') === 'list' ? 'list' : 'grid')
	watch(view, v => writeStored('avenvail.files.view', v))

	const wide = useMinWidth(1280)
	const treeWide = useMinWidth(1024)
	const treeOpen = ref(false)

	const explorerOpen = ref(true)
	const explorerWidth = ref(240)
	onMounted(() => {
		explorerOpen.value = readStored('avenvail.files.explorer') !== 'closed'
		const width = Number(readStored('avenvail.files.explorerWidth'))
		if (width) explorerWidth.value = Math.min(explorerMax, Math.max(explorerMin, width))
	})
	watch(explorerOpen, v => writeStored('avenvail.files.explorer', v ? 'open' : 'closed'))

	function toggleExplorer() {
		if (treeWide.value) explorerOpen.value = !explorerOpen.value
		else treeOpen.value = true
	}

	function resizeExplorer(width: number) {
		explorerWidth.value = Math.round(Math.min(explorerMax, Math.max(explorerMin, width)))
		writeStored('avenvail.files.explorerWidth', String(explorerWidth.value))
	}

	function startResize(e: PointerEvent) {
		const startX = e.clientX
		const start = explorerWidth.value
		const move = (ev: PointerEvent) => resizeExplorer(start + ev.clientX - startX)
		window.addEventListener('pointermove', move)
		window.addEventListener('pointerup', () => window.removeEventListener('pointermove', move), { once: true })
	}

	function onResizeKey(e: KeyboardEvent) {
		if (e.key === 'ArrowLeft') resizeExplorer(explorerWidth.value - 16)
		else if (e.key === 'ArrowRight') resizeExplorer(explorerWidth.value + 16)
		else return
		e.preventDefault()
	}

	const gutter = ref(0)
	let gutterObserver: ResizeObserver | undefined
	onMounted(() => {
		gutterObserver = new ResizeObserver(() => {
			const el = workspace.value
			gutter.value = el ? el.offsetWidth - el.clientWidth : 0
		})
		watch(workspace, (el, old) => {
			if (old) gutterObserver?.unobserve(old)
			if (el) gutterObserver?.observe(el)
		}, { immediate: true })
	})
	onBeforeUnmount(() => gutterObserver?.disconnect())

	return { view, wide, treeWide, treeOpen, explorerOpen, explorerWidth, explorerMin, explorerMax, toggleExplorer, resizeExplorer, startResize, onResizeKey, gutter }
}
