<template>
	<div ref="anchor" :style="expanded ? { height: `${inlineHeight + 46}px` } : undefined">
		<Teleport to="body" :disabled="!expanded">
			<div
				ref="frame"
				class="dark flex flex-col overflow-hidden border border-(--ui-border-accented) bg-[#101014]"
				:class="expanded ? 'fixed inset-0 z-100 rounded-none' : 'relative rounded-xl'"
				:role="expanded ? 'dialog' : undefined"
				:aria-modal="expanded ? 'true' : undefined"
				:aria-label="expanded ? `${name} workflow` : undefined"
				@keydown="onKey"
			>
				<div
					ref="view"
					class="relative overflow-hidden outline-none focus-visible:ring-2 focus-visible:ring-primary focus-visible:ring-inset"
					:class="[dragging ? 'cursor-grabbing' : 'cursor-grab', expanded ? 'min-h-0 flex-1 touch-none' : 'shrink-0 touch-pan-y']"
					:style="ready && !expanded ? { height: `${inlineHeight}px` } : undefined"
					tabindex="0"
					:aria-label="`${alt} Drag to move around; use the buttons or Ctrl and the mouse wheel to zoom.`"
					role="img"
					@pointerdown="onDown"
					@pointermove="onMove"
					@pointerup="onUp"
					@pointercancel="onUp"
					@wheel="onWheel"
				>
					<img
						:src="`/workflows/${slug}/${layout === 'vertical' ? 'canvas-vertical.webp' : 'canvas.webp'}`"
						:width="size.width"
						:height="size.height"
						alt=""
						draggable="false"
						decoding="async"
						class="max-w-none select-none"
						:class="ready ? 'absolute top-0 left-0 origin-top-left' : 'block h-auto w-full'"
						:style="ready ? { width: `${size.width}px`, height: `${size.height}px`, transform: `translate(${x}px, ${y}px) scale(${scale})` } : undefined"
					>
					<div aria-hidden="true" class="pointer-events-none absolute inset-y-0 left-0 w-16 bg-linear-to-r from-[#101014] to-transparent transition-opacity" :class="offscreen.left ? 'opacity-100' : 'opacity-0'" />
					<div aria-hidden="true" class="pointer-events-none absolute inset-y-0 right-0 w-20 bg-linear-to-l from-[#101014] to-transparent transition-opacity" :class="offscreen.right ? 'opacity-100' : 'opacity-0'" />
				</div>
				<div v-if="ready" class="flex flex-wrap items-center gap-1 border-t border-default bg-default/80 px-2 py-1.5">
					<UButton icon="i-lucide-zoom-out" color="neutral" variant="ghost" size="sm" aria-label="Zoom out" title="Zoom out" @click="zoomBy(1 / 1.25)" />
					<UButton color="neutral" variant="ghost" size="sm" class="w-14 justify-center tabular-nums" :label="`${Math.round(scale * 100)}%`" aria-label="Zoom to 100%" title="Zoom to 100%" @click="zoomTo(1)" />
					<UButton icon="i-lucide-zoom-in" color="neutral" variant="ghost" size="sm" aria-label="Zoom in" title="Zoom in" @click="zoomBy(1.25)" />
					<UButton icon="i-lucide-scan" color="neutral" variant="ghost" size="sm" aria-label="Show the whole workflow" title="Show the whole workflow" @click="showAll()" />
					<UButton
						v-if="shot.vertical"
						:icon="layout === 'vertical' ? 'i-lucide-arrow-right-left' : 'i-lucide-arrow-down-up'"
						color="neutral"
						variant="ghost"
						size="sm"
						:aria-label="layout === 'vertical' ? 'Lay out left to right' : 'Lay out top to bottom'"
						:title="layout === 'vertical' ? 'Lay out left to right' : 'Lay out top to bottom'"
						@click="setLayout(layout === 'vertical' ? 'horizontal' : 'vertical', true)"
					/>
					<span class="flex-1" />
					<span v-if="overflows && !expanded" class="hidden px-2 text-sm text-muted md:inline">Drag to see the rest</span>
					<a :href="demoUrl" class="hidden px-2 text-sm text-muted hover:text-highlighted sm:inline">Each step's settings are in the demo</a>
					<UButton
						:icon="expanded ? 'i-lucide-minimize-2' : 'i-lucide-maximize-2'"
						color="neutral"
						variant="ghost"
						size="sm"
						:aria-label="expanded ? 'Close' : 'Expand'"
						:title="expanded ? 'Close' : 'Expand'"
						@click="setExpanded(!expanded)"
					/>
				</div>
			</div>
		</Teleport>
	</div>
</template>

<script setup lang="ts">
type Size = { width: number, height: number }
const props = defineProps<{ slug: string, name: string, alt: string, demoUrl: string, shot: Size & { vertical?: Size } }>()

const padding = 16
const inlineMax = 640
/** The smallest scale at which step names stay readable on the page. */
const readable = 0.8
const anchor = ref<HTMLElement>()
const frame = ref<HTMLElement>()
const view = ref<HTMLElement>()
const ready = ref(false)
const expanded = ref(false)
const layout = ref<'horizontal' | 'vertical'>('horizontal')
const scale = ref(1)
const x = ref(0)
const y = ref(0)
const inlineHeight = ref(0)
const dragging = ref(false)
const overflows = ref(false)
/** Which sides have steps out of view, to fade that edge. */
const offscreen = ref({ left: false, right: false })
const size = computed<Size>(() => layout.value === 'vertical' && props.shot.vertical ? props.shot.vertical : props.shot)

function fitScale(s: Size, width: number, height: number) {
	return Math.min(1, (width - 2 * padding) / s.width, (height - 2 * padding) / s.height)
}

function available() {
	const width = (expanded.value ? frame.value : anchor.value)?.clientWidth ?? 0
	const height = expanded.value ? (view.value?.clientHeight ?? window.innerHeight) : inlineMax
	return { width, height }
}

/**
 * On the page: the whole workflow when it fits at a readable size, otherwise left to right at that size with the rest
 * a drag away, or top to bottom on a narrow screen. Expanded: the layout that shows the whole workflow largest.
 */
function choose() {
	const { width, height } = available()
	const vertical = props.shot.vertical
	if (expanded.value) {
		layout.value = vertical && fitScale(vertical, width, height) > fitScale(props.shot, width, height) * 1.05 ? 'vertical' : 'horizontal'
	}
	else {
		const wide = fitScale(props.shot, width, Infinity)
		layout.value = wide < readable && vertical && width < 768 ? 'vertical' : 'horizontal'
	}
	resize()
}

/**
 * The starting scale. Expanded, and top to bottom on the page: the whole workflow, since touch screens scroll the page on a
 * vertical drag. Left to right on the page: the whole width, but never below a readable size, with the rest a sideways drag away.
 */
function startScale(width: number, height: number) {
	if (expanded.value || layout.value === 'vertical') return fitScale(size.value, width, height)
	return Math.min(Math.max(readable, fitScale(size.value, width, Infinity)), fitScale(size.value, Infinity, height))
}

function resize() {
	const { width, height } = available()
	const s = startScale(width, height)
	if (!expanded.value) inlineHeight.value = Math.min(inlineMax, Math.max(160, Math.round(size.value.height * s + 2 * padding)))
	nextTick(fit)
}

function setLayout(next: 'horizontal' | 'vertical', keep = false) {
	layout.value = next
	if (keep) resize()
}

function clamp() {
	const box = view.value
	if (!box) return
	const w = size.value.width * scale.value
	const h = size.value.height * scale.value
	x.value = w + 2 * padding <= box.clientWidth ? (box.clientWidth - w) / 2 : Math.min(padding, Math.max(box.clientWidth - w - padding, x.value))
	y.value = h + 2 * padding <= box.clientHeight ? (box.clientHeight - h) / 2 : Math.min(padding, Math.max(box.clientHeight - h - padding, y.value))
	overflows.value = w + 2 * padding > box.clientWidth + 1 || h + 2 * padding > box.clientHeight + 1
	offscreen.value = { left: x.value < 0, right: x.value + w > box.clientWidth + 1 }
}

/** Back to the starting view, from the first step. */
function fit() {
	const box = view.value
	if (!box) return
	scale.value = startScale(box.clientWidth, box.clientHeight)
	x.value = padding
	y.value = padding
	clamp()
}

function showAll() {
	const box = view.value
	if (!box) return
	scale.value = fitScale(size.value, box.clientWidth, box.clientHeight)
	clamp()
}

function zoomTo(next: number, at?: { x: number, y: number }) {
	const box = view.value
	if (!box) return
	const s = Math.min(2, Math.max(0.2, next))
	const px = at?.x ?? box.clientWidth / 2
	const py = at?.y ?? box.clientHeight / 2
	x.value = px - (px - x.value) * (s / scale.value)
	y.value = py - (py - y.value) * (s / scale.value)
	scale.value = s
	clamp()
}

function zoomBy(factor: number) {
	zoomTo(scale.value * factor)
}

let start: { px: number, py: number, x: number, y: number } | null = null
function onDown(e: PointerEvent) {
	if (e.button !== 0) return
	start = { px: e.clientX, py: e.clientY, x: x.value, y: y.value }
	dragging.value = true
	view.value?.setPointerCapture(e.pointerId)
}
function onMove(e: PointerEvent) {
	if (!start) return
	x.value = start.x + e.clientX - start.px
	y.value = start.y + e.clientY - start.py
	clamp()
}
function onUp() {
	start = null
	dragging.value = false
}

function onWheel(e: WheelEvent) {
	const rect = view.value!.getBoundingClientRect()
	if (e.ctrlKey || e.metaKey) {
		e.preventDefault()
		zoomTo(scale.value * Math.exp(-e.deltaY / 300), { x: e.clientX - rect.left, y: e.clientY - rect.top })
	}
	else if (!expanded.value && Math.abs(e.deltaX) > Math.abs(e.deltaY)) {
		e.preventDefault()
		x.value -= e.deltaX
		clamp()
	}
	else if (expanded.value) {
		e.preventDefault()
		x.value -= e.shiftKey ? e.deltaY : e.deltaX
		y.value -= e.shiftKey ? 0 : e.deltaY
		clamp()
	}
}

function onKey(e: KeyboardEvent) {
	const moves: Record<string, [number, number]> = { ArrowLeft: [60, 0], ArrowRight: [-60, 0], ArrowUp: [0, 60], ArrowDown: [0, -60] }
	if (e.key === 'Tab') {
		if (expanded.value) trapFocus(e)
		return
	}
	if (e.key === 'Escape' && expanded.value) setExpanded(false)
	else if (e.key === '+' || e.key === '=') zoomBy(1.25)
	else if (e.key === '-') zoomBy(1 / 1.25)
	else if (e.key === '0') showAll()
	else if (moves[e.key] && e.target === view.value) {
		x.value += moves[e.key]![0]
		y.value += moves[e.key]![1]
		clamp()
	}
	else return
	e.preventDefault()
}

/** Keeps Tab inside the expanded viewer, which covers the page. */
function trapFocus(e: KeyboardEvent) {
	const focusable = [...frame.value?.querySelectorAll<HTMLElement>('a[href], button:not([disabled]), [tabindex="0"]') ?? []]
	const first = focusable[0]
	const last = focusable.at(-1)
	if (!first || !last) return
	if (e.shiftKey && document.activeElement === first) {
		last.focus()
		e.preventDefault()
	}
	else if (!e.shiftKey && document.activeElement === last) {
		first.focus()
		e.preventDefault()
	}
}

let opener: HTMLElement | null = null
function setExpanded(next: boolean) {
	if (next) opener = document.activeElement as HTMLElement | null
	expanded.value = next
	document.documentElement.style.overflow = next ? 'hidden' : ''
	nextTick(() => {
		choose()
		if (next) view.value?.focus()
		else (opener?.isConnected ? opener : view.value)?.focus()
	})
}

function onWindowResize() {
	if (expanded.value) choose()
}

let observer: ResizeObserver | undefined
let lastWidth = 0
onMounted(() => {
	ready.value = true
	nextTick(choose)
	observer = new ResizeObserver(() => {
		const width = anchor.value?.clientWidth ?? 0
		if (!expanded.value && width !== lastWidth) {
			lastWidth = width
			choose()
		}
	})
	observer.observe(anchor.value!)
	window.addEventListener('resize', onWindowResize)
})
onBeforeUnmount(() => {
	observer?.disconnect()
	window.removeEventListener('resize', onWindowResize)
	document.documentElement.style.overflow = ''
})
</script>
