interface WorkflowEditorViewOptions {
	id: () => string
	selected: Ref<string | null>
	/** Whether a step id still names a step or the trigger. */
	exists: (stepId: string) => boolean
	/** Scrolls the canvas to a step. */
	reveal: (stepId: string) => void
}

const panelLimits = { min: 320, max: 600 }

/** The editor's canvas or outline view and its inspector panel: width, pinning, and what each tab remembers. */
export function useWorkflowEditorView(o: WorkflowEditorViewOptions) {
	const view = ref<'canvas' | 'outline'>(import.meta.client && window.matchMedia('(min-width: 768px)').matches ? 'canvas' : 'outline')
	const panelWidth = ref(400)
	const panelPinned = ref(false)
	const panelOpen = ref(false)
	const contextKey = computed(() => `avenvail:workflow-context:${o.id()}`)

	onMounted(() => {
		try {
			const width = Number(localStorage.getItem('avenvail:workflow-panel-width'))
			if (width) panelWidth.value = Math.min(panelLimits.max, Math.max(panelLimits.min, width))
			panelPinned.value = localStorage.getItem('avenvail:workflow-panel-pinned') === 'true'
			const context = JSON.parse(sessionStorage.getItem(contextKey.value) ?? 'null') as { selected?: string | null, view?: 'canvas' | 'outline' } | null
			if (context?.view) view.value = context.view
			if (context?.selected && o.exists(context.selected)) o.selected.value = context.selected
		}
		catch {}
		panelOpen.value = panelPinned.value || !!o.selected.value
	})

	watch([o.selected, () => view.value], ([value, mode]) => {
		try {
			sessionStorage.setItem(contextKey.value, JSON.stringify({ selected: value, view: mode }))
		}
		catch {}
	})

	function setPanelWidth(width: number) {
		panelWidth.value = Math.round(Math.min(panelLimits.max, Math.max(panelLimits.min, width)))
		try {
			localStorage.setItem('avenvail:workflow-panel-width', String(panelWidth.value))
		}
		catch {}
	}

	function setPanelOpen(open: boolean) {
		panelOpen.value = open
		if (!open && panelPinned.value) setPanelPinned(false)
		if (open && o.selected.value) revealSelected()
	}

	function setPanelPinned(pinned: boolean) {
		panelPinned.value = pinned
		if (pinned) panelOpen.value = true
		try {
			localStorage.setItem('avenvail:workflow-panel-pinned', String(pinned))
		}
		catch {}
	}

	function revealSelected() {
		const stepId = o.selected.value
		if (stepId) nextTick(() => setTimeout(() => o.reveal(stepId), 60))
	}

	watch(o.selected, (value) => {
		if (value) {
			const opening = !panelOpen.value
			panelOpen.value = true
			if (opening) revealSelected()
		}
		else if (!panelPinned.value) {
			panelOpen.value = false
		}
	})

	function startResize(e: PointerEvent) {
		const startX = e.clientX
		const startWidth = panelWidth.value
		const target = e.currentTarget as HTMLElement
		target.setPointerCapture(e.pointerId)
		const move = (m: PointerEvent) => setPanelWidth(startWidth + startX - m.clientX)
		const up = () => {
			target.removeEventListener('pointermove', move)
			target.removeEventListener('pointerup', up)
		}
		target.addEventListener('pointermove', move)
		target.addEventListener('pointerup', up)
	}

	/** Focuses the first setting of a step that was just added, once its inspector has rendered. */
	function focusStep(stepId: string) {
		nextTick(() => requestAnimationFrame(() => {
			if (o.selected.value !== stepId) return
			const panel = document.querySelector<HTMLElement>('[data-testid="inspector"]')
			const field = panel?.querySelector<HTMLElement>('[data-testid^="setting-"] :is(input, textarea, button[role="combobox"], [role="textbox"], [tabindex="0"], button):not([data-testid="value-mode"])')
			const target = field ?? panel?.querySelector<HTMLElement>('[data-testid="step-configure"]') ?? panel?.querySelector<HTMLElement>('[data-testid="step-more"], [data-testid="change-trigger"]')
			target?.focus({ preventScroll: true })
			target?.scrollIntoView({ block: 'nearest' })
		}))
	}

	return {
		view,
		panelLimits,
		panelWidth: computed(() => panelWidth.value),
		panelPinned: computed(() => panelPinned.value),
		panelOpen: computed(() => panelOpen.value),
		setPanelWidth,
		setPanelOpen,
		setPanelPinned,
		startResize,
		focusStep,
	}
}
