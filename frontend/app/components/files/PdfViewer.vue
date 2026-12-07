<template>
	<div class="flex flex-col h-full min-h-0" data-testid="pdf-viewer">
		<div v-if="pageCount > 0" class="flex items-center justify-center gap-1 h-10 shrink-0 px-2 border-b border-default bg-default">
			<span class="px-2 text-meta text-muted tabular-nums" data-testid="pdf-page">
				{{ t('pdf.page', { n: page, total: pageCount }) }}
			</span>
			<USeparator orientation="vertical" class="h-5 mx-1" />
			<AppIconButton icon="i-lucide-zoom-out" size="sm" :label="t('pdf.zoomOut')" :disabled="zoom <= pdfZoomSteps[0]" @click="setZoom(zoomOut(zoom))" />
			<span class="w-12 text-center text-meta text-muted tabular-nums" data-testid="pdf-zoom">{{ Math.round(zoom * 100) }}%</span>
			<AppIconButton icon="i-lucide-zoom-in" size="sm" :label="t('pdf.zoomIn')" :disabled="zoom >= pdfZoomSteps[pdfZoomSteps.length - 1]!" @click="setZoom(zoomIn(zoom))" />
			<AppIconButton icon="i-lucide-move-horizontal" size="sm" :label="t('pdf.fit')" @click="fit" />
		</div>

		<div ref="scroller" class="relative flex-1 min-h-0 overflow-auto" @scroll.passive="onScroll">
			<div v-if="needsPassword" class="h-full grid place-items-center p-6">
				<form class="w-full max-w-sm space-y-3" data-testid="pdf-password" @submit.prevent="submitPassword">
					<UAlert
						:color="passwordWrong ? 'error' : 'neutral'" variant="subtle" icon="i-lucide-lock"
						:title="t(passwordWrong ? 'pdf.passwordWrong' : 'pdf.passwordTitle')" :description="t('pdf.passwordHelp')"
					/>
					<UFormField :label="t('pdf.password')">
						<UInput v-model="password" type="password" autocomplete="off" class="w-full" autofocus />
					</UFormField>
					<UButton type="submit" :label="t('pdf.open')" :disabled="!password" block />
				</form>
			</div>
			<div v-else-if="error" class="h-full grid place-items-center p-6">
				<UAlert color="error" variant="subtle" icon="i-lucide-file-x" :title="t('pdf.loadError')" :description="error" class="max-w-md" />
			</div>
			<div v-else-if="pageCount === 0" class="h-full grid place-items-center">
				<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin motion-reduce:animate-none text-muted" />
			</div>
			<div v-else class="flex flex-col items-center gap-4 p-4 w-max min-w-full">
				<div
					v-for="(size, i) in sizes" :key="i" ref="pageEls" :data-page="i + 1"
					class="relative shrink-0 bg-default shadow-sm ring ring-default"
					:style="{ width: `${size.width * zoom * cssUnitsPerPoint}px`, height: `${size.height * zoom * cssUnitsPerPoint}px` }"
					role="img" :aria-label="t('pdf.pageLabel', { n: i + 1 })"
				/>
			</div>
		</div>
	</div>
</template>

<script setup lang="ts">
import type { PDFDocumentLoadingTask, PDFDocumentProxy, PDFPageProxy, RenderTask } from 'pdfjs-dist'

const props = defineProps<{ url: string }>()

const { t } = useI18n()

const scroller = ref<HTMLElement>()
const pageEls = ref<HTMLElement[]>([])
const pageCount = ref(0)
const sizes = ref<{ width: number, height: number }[]>([])
const zoom = ref(1)
const page = ref(1)
const error = ref<string | null>(null)
const needsPassword = ref(false)
const passwordWrong = ref(false)
const password = ref('')

// pdf.js objects stay out of Vue's reactivity: their private fields break inside proxies.
let task: PDFDocumentLoadingTask | null = null
let doc: PDFDocumentProxy | null = null
let sendPassword: ((password: string) => void) | null = null
let observer: IntersectionObserver | null = null
const visible = new Set<number>()
const rendered = new Map<number, { zoom: number, canvas: HTMLCanvasElement, task: RenderTask | null }>()

watch(() => props.url, open, { immediate: true })
onBeforeUnmount(close)

async function open(url: string) {
	close()
	error.value = null
	needsPassword.value = false
	passwordWrong.value = false
	password.value = ''
	pageCount.value = 0
	page.value = 1
	try {
		const pdfjs = await loadPdfjs()
		if (url !== props.url) return
		const current = task = pdfjs.getDocument({ url, ...pdfAssets, enableXfa: false })
		current.onPassword = (update: (password: string) => void, reason: number) => {
			sendPassword = update
			passwordWrong.value = reason === pdfjs.PasswordResponses.INCORRECT_PASSWORD
			needsPassword.value = true
		}
		const loaded = await current.promise
		if (task !== current) return
		doc = loaded
		needsPassword.value = false
		const first = (await loaded.getPage(1)).getViewport({ scale: 1 })
		if (task !== current) return
		sizes.value = Array.from({ length: loaded.numPages }, () => ({ width: first.width, height: first.height }))
		pageCount.value = loaded.numPages
		zoom.value = autoZoom(first, boxSize())
		await nextTick()
		observe()
	}
	catch (e) {
		if (url === props.url && !(e instanceof Error && e.name === 'AbortException')) {
			error.value = e instanceof Error ? e.message : String(e)
		}
	}
}

function close() {
	observer?.disconnect()
	observer = null
	visible.clear()
	for (const r of rendered.values()) r.task?.cancel()
	rendered.clear()
	sendPassword = null
	const old = task
	task = null
	doc = null
	void old?.destroy()
}

function submitPassword() {
	if (!sendPassword || !password.value) return
	needsPassword.value = false
	sendPassword(password.value)
	password.value = ''
}

function boxSize() {
	return { width: scroller.value?.clientWidth ?? 800, height: scroller.value?.clientHeight ?? 600 }
}

function observe() {
	observer = new IntersectionObserver((entries) => {
		for (const entry of entries) {
			const n = Number((entry.target as HTMLElement).dataset.page)
			if (entry.isIntersecting) {
				visible.add(n)
				void renderPage(n)
			}
			else {
				visible.delete(n)
				rendered.get(n)?.task?.cancel()
				rendered.delete(n)
				;(entry.target as HTMLElement).replaceChildren()
			}
		}
	}, { root: scroller.value, rootMargin: '100% 0px' })
	for (const el of pageEls.value) observer.observe(el)
}

async function renderPage(n: number) {
	const current = doc
	const existing = rendered.get(n)
	if (!current || (existing && existing.zoom === zoom.value)) return
	existing?.task?.cancel()
	const at = zoom.value
	const canvas = document.createElement('canvas')
	canvas.className = 'absolute inset-0 size-full'
	const entry = { zoom: at, canvas, task: null as RenderTask | null }
	rendered.set(n, entry)
	let pdfPage: PDFPageProxy
	try {
		pdfPage = await current.getPage(n)
	}
	catch {
		return
	}
	if (doc !== current || rendered.get(n) !== entry) return
	const base = pdfPage.getViewport({ scale: 1 })
	const size = sizes.value[n - 1]
	if (size && (size.width !== base.width || size.height !== base.height)) {
		sizes.value[n - 1] = { width: base.width, height: base.height }
	}
	const cssWidth = base.width * at * cssUnitsPerPoint
	const cssHeight = base.height * at * cssUnitsPerPoint
	const scale = canvasScale(cssWidth, cssHeight, window.devicePixelRatio || 1)
	const viewport = pdfPage.getViewport({ scale: at * cssUnitsPerPoint * scale })
	canvas.width = Math.floor(viewport.width)
	canvas.height = Math.floor(viewport.height)
	entry.task = pdfPage.render({ canvas, viewport })
	try {
		await entry.task.promise
	}
	catch {
		return
	}
	entry.task = null
	const el = pageEls.value.find(e => Number(e.dataset.page) === n)
	if (rendered.get(n) !== entry || !el) return
	el.replaceChildren(canvas)
}

function setZoom(value: number) {
	const box = scroller.value
	const ratio = box && box.scrollHeight > 0 ? (box.scrollTop + box.clientHeight / 2) / box.scrollHeight : 0
	zoom.value = value
	nextTick(() => {
		if (box) box.scrollTop = ratio * box.scrollHeight - box.clientHeight / 2
		for (const n of visible) void renderPage(n)
	})
}

function fit() {
	const size = sizes.value[page.value - 1]
	if (size) setZoom(autoZoom(size, boxSize()))
}

function onScroll() {
	const box = scroller.value
	if (!box) return
	if (box.scrollTop + box.clientHeight >= box.scrollHeight - 2) {
		page.value = pageCount.value
		return
	}
	const top = box.getBoundingClientRect().top - box.scrollTop
	page.value = currentPage(pageEls.value.map((el) => {
		const r = el.getBoundingClientRect()
		return { top: r.top - top, bottom: r.bottom - top }
	}), box.scrollTop, box.clientHeight)
}
</script>
