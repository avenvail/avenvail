<template>
	<div class="min-h-full p-4 sm:p-8" data-testid="document-viewer">
		<div v-if="state === 'loading'" class="h-full min-h-40 grid place-items-center">
			<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin motion-reduce:animate-none text-muted" />
		</div>
		<!-- eslint-disable-next-line vue/no-v-html -- sanitized by sanitizeDocumentHtml -->
		<article v-else-if="state === 'html'" class="document-page mx-auto max-w-3xl rounded-md border border-default bg-default px-6 py-8 sm:px-14 sm:py-12 shadow-xs" data-testid="document-html" v-html="html" />
		<template v-else-if="state === 'text'">
			<p class="mx-auto max-w-3xl mb-3 flex items-center gap-2 text-meta text-muted" data-testid="document-text-note">
				<UIcon name="i-lucide-info" class="size-4 shrink-0" />
				{{ t('preview.documentText') }}
			</p>
			<article class="mx-auto max-w-3xl rounded-md border border-default bg-default px-6 py-8 sm:px-14 sm:py-12 text-default leading-relaxed whitespace-pre-wrap break-words" data-testid="document-text">
				{{ text }}
			</article>
		</template>
		<div v-else class="h-full min-h-60 grid place-items-center">
			<UEmpty
				:icon="fileIcon(file.mimeType)"
				:title="t('preview.documentNoText')"
				:description="t('preview.documentNoTextHint')"
				:actions="[{ label: t('fileDetail.download'), icon: 'i-lucide-download', color: 'neutral', variant: 'outline', to: `${file.contentUrl}?download=1`, external: true }]"
			/>
		</div>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ file: { mimeType: string, size: number, contentUrl: string }, textUrl: string | null }>()

const { t } = useI18n()

const state = ref<'loading' | 'html' | 'text' | 'empty'>('loading')
const html = ref('')
const text = ref('')

let renders = 0
let converting = false
let aborter: AbortController | undefined

async function fetchOk(url: string, signal: AbortSignal) {
	const response = await fetch(url, { credentials: 'same-origin', signal })
	if (!response.ok) throw new Error(String(response.status))
	return response
}

async function showText(seq: number, signal: AbortSignal) {
	const url = props.textUrl
	let value = ''
	if (url) {
		try {
			value = await (await fetchOk(url, signal)).text()
		}
		catch { /* nothing to show */ }
	}
	if (seq !== renders) return
	text.value = value
	state.value = value.trim() ? 'text' : 'empty'
}

async function render() {
	const seq = ++renders
	aborter?.abort()
	aborter = new AbortController()
	const { signal } = aborter
	if (isWordDocument(props.file.mimeType) && props.file.size <= maxWordPreviewBytes) {
		converting = true
		try {
			const value = await wordToHtml(await (await fetchOk(props.file.contentUrl, signal)).arrayBuffer(), signal)
			if (seq !== renders) return
			if (value.trim()) {
				html.value = value
				state.value = 'html'
				return
			}
		}
		catch {
			if (seq !== renders) return
		}
		finally {
			converting = false
		}
	}
	await showText(seq, signal)
}

watch(() => props.textUrl, () => {
	if (state.value === 'html' || converting) return
	const seq = ++renders
	aborter?.abort()
	aborter = new AbortController()
	showText(seq, aborter.signal)
})
onMounted(render)
onBeforeUnmount(() => aborter?.abort())
</script>

<style scoped>
.document-page {
	color: var(--ui-text);
	line-height: 1.6;
	overflow-wrap: break-word;
}
.document-page :deep(> * + *) {
	margin-top: 0.75em;
}
.document-page :deep(h1),
.document-page :deep(h2),
.document-page :deep(h3),
.document-page :deep(h4),
.document-page :deep(h5),
.document-page :deep(h6) {
	color: var(--ui-text-highlighted);
	font-weight: 600;
	line-height: 1.3;
	margin-top: 1.4em;
}
.document-page :deep(h1) {
	font-size: 1.75rem;
}
.document-page :deep(h2) {
	font-size: 1.375rem;
}
.document-page :deep(h3) {
	font-size: 1.125rem;
}
.document-page :deep(:first-child) {
	margin-top: 0;
}
.document-page :deep(ul) {
	list-style: disc;
	padding-inline-start: 1.5em;
}
.document-page :deep(ol) {
	list-style: decimal;
	padding-inline-start: 1.5em;
}
.document-page :deep(li + li) {
	margin-top: 0.25em;
}
.document-page :deep(a) {
	color: var(--ui-primary);
	text-decoration: underline;
	text-underline-offset: 2px;
}
.document-page :deep(img) {
	max-width: 100%;
	height: auto;
	display: inline-block;
}
.document-page :deep(table) {
	border-collapse: collapse;
	width: 100%;
	font-size: 0.875rem;
}
.document-page :deep(th),
.document-page :deep(td) {
	border: 1px solid var(--ui-border);
	padding: 0.375rem 0.5rem;
	vertical-align: top;
	text-align: start;
}
.document-page :deep(th) {
	background: var(--ui-bg-elevated);
	font-weight: 600;
}
.document-page :deep(blockquote) {
	border-inline-start: 3px solid var(--ui-border-accented);
	padding-inline-start: 1em;
	color: var(--ui-text-muted);
}
.document-page :deep(sup) {
	font-size: 0.75em;
}
</style>
