/** How far `el` sits below the top of `scroller`'s content, kept current as the content above it changes size. */
export function useScrollMargin(el: () => HTMLElement | null | undefined, scroller: () => HTMLElement | null | undefined) {
	const margin = ref(0)
	let frame = 0

	function measure() {
		frame = 0
		const target = el()
		const parent = scroller()
		if (!target || !parent) return
		const next = Math.round(target.getBoundingClientRect().top - parent.getBoundingClientRect().top + parent.scrollTop)
		if (next !== margin.value) margin.value = next
	}

	function schedule() {
		if (!frame) frame = requestAnimationFrame(measure)
	}

	let resize: ResizeObserver | undefined
	let mutation: MutationObserver | undefined
	function observe(parent: HTMLElement) {
		resize?.disconnect()
		resize = new ResizeObserver(schedule)
		resize.observe(parent)
		const target = el()
		for (const child of parent.children) {
			if (!target || !child.contains(target)) resize.observe(child)
		}
	}

	watch(scroller, (parent) => {
		mutation?.disconnect()
		resize?.disconnect()
		if (!parent) return
		observe(parent)
		mutation = new MutationObserver(() => {
			observe(parent)
			schedule()
		})
		mutation.observe(parent, { childList: true })
		measure()
	}, { immediate: true, flush: 'post' })

	onMounted(() => {
		const parent = scroller()
		if (parent) observe(parent)
		measure()
	})
	onBeforeUnmount(() => {
		mutation?.disconnect()
		resize?.disconnect()
		if (frame) cancelAnimationFrame(frame)
	})

	return margin
}
