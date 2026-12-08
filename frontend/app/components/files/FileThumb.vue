<template>
	<div ref="root" class="absolute inset-0 grid place-items-center bg-elevated">
		<img v-if="kind === 'image'" :src="src" alt="" loading="lazy" class="absolute inset-0 size-full object-contain" @error="broken = true">
		<div
			v-else-if="(kind === 'text' || kind === 'document') && snippet !== null"
			class="absolute inset-x-[12%] top-[10%] -bottom-px rounded-t-sm border border-b-0 border-default bg-default overflow-hidden mask-b-from-70%"
			aria-hidden="true"
			data-testid="text-thumb"
		>
			<pre
				class="m-0 font-mono [font-variant-ligatures:none] text-muted whitespace-pre-wrap break-words select-none"
				:class="compact ? 'p-1 text-[4px] leading-[6px]' : 'p-3 text-[8px] leading-[12px]'"
			>{{ snippet }}</pre>
		</div>
		<UIcon v-else :name="fileIcon(file.mimeType)" class="text-dimmed" :class="compact ? 'size-6' : 'size-10'" />
		<span
			v-if="duration && !compact"
			class="absolute bottom-2 start-2 inline-flex items-center gap-1 rounded-sm bg-default/90 px-1.5 py-0.5 text-xs text-default tabular-nums shadow-xs ring ring-default"
			data-testid="file-duration"
		>
			<UIcon :name="file.mimeType.startsWith('audio/') ? 'i-lucide-music' : 'i-lucide-play'" class="size-3" />
			{{ duration }}
		</span>
		<span
			v-if="kind === 'document' && snippet !== null"
			class="absolute grid place-items-center rounded-sm bg-default ring ring-default text-muted"
			:class="compact ? 'end-0.5 bottom-0.5 size-3.5' : 'end-2 bottom-2 size-6'"
			aria-hidden="true"
			data-testid="document-badge"
		>
			<UIcon :name="fileIcon(file.mimeType)" :class="compact ? 'size-2.5' : 'size-4'" />
		</span>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ file: Pick<FileItem, 'id' | 'mimeType' | 'contentUrl' | 'thumbnailUrl'> & { textUrl?: string | null, durationMs?: number | null }, compact?: boolean }>()

const broken = ref(false)
const kind = computed(() => broken.value ? 'other' : props.file.thumbnailUrl ? 'image' : previewKind(props.file.mimeType))
const src = computed(() => props.file.thumbnailUrl ?? props.file.contentUrl)
const duration = computed(() => formatMediaDuration(props.file.durationMs))
watch(src, () => { broken.value = false })
const root = ref<HTMLElement>()
const snippet = ref<string | null>(null)
let observer: IntersectionObserver | undefined

const snippetUrl = computed(() => kind.value === 'text' ? props.file.contentUrl : kind.value === 'document' ? props.file.textUrl ?? null : null)

async function loadSnippet() {
	const url = snippetUrl.value
	if (!url) return
	const text = kind.value === 'text'
		? await textSnippet(props.file.id, url, undefined, props.file.mimeType)
		: await textSnippet(url, url)
	if (snippetUrl.value !== url) return
	snippet.value = text === null ? null : text.split(/\r?\n/).slice(0, 30).join('\n')
}

let seen = false
function observe() {
	if (!root.value || observer) return
	observer = new IntersectionObserver((entries) => {
		if (!entries.some(e => e.isIntersecting)) return
		observer?.disconnect()
		seen = true
		loadSnippet()
	}, { rootMargin: '200px' })
	observer.observe(root.value)
}

watch(snippetUrl, (url) => {
	if (!url) snippet.value = null
	else if (seen) loadSnippet()
	else observe()
})
onMounted(() => { if (snippetUrl.value) observe() })
onBeforeUnmount(() => observer?.disconnect())
</script>
