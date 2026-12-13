<template>
	<UModal
		:open="true"
		fullscreen
		:title="file?.name ?? t('preview.title')"
		:description="t('preview.description')"
		:ui="{ content: 'flex flex-col' }"
		:content="{ onOpenAutoFocus: focusStage }"
		@update:open="(open: boolean) => { if (!open) emit('close') }"
	>
		<template #content>
			<div ref="stage" tabindex="-1" class="flex flex-col h-full min-h-0 outline-none" data-testid="file-preview">
				<header class="flex items-center gap-2 h-(--ui-header-height) shrink-0 ps-4 pe-2 border-b border-default bg-default">
					<UIcon v-if="file" :name="fileIcon(file.mimeType)" class="size-4 shrink-0 text-muted" />
					<h2 class="min-w-0 truncate font-semibold text-highlighted" data-testid="preview-name">
						{{ file?.name }}
					</h2>
					<span v-if="file" class="hidden sm:inline shrink-0 text-meta text-muted tabular-nums">
						{{ formatBytes(file.size) }}
					</span>
					<span v-if="index >= 0 && items.length > 1" class="shrink-0 text-meta text-muted tabular-nums" data-testid="preview-position">
						· {{ t('preview.position', { n: index + 1, total: items.length }) }}
					</span>
					<div class="ms-auto flex items-center gap-1 shrink-0">
						<AppIconButton v-if="file" :to="`${file.contentUrl}?download=1`" external icon="i-lucide-download" :label="t('fileDetail.download')" />
						<AppIconButton icon="i-lucide-info" :label="t('preview.details')" @click="emit('details', id)" />
						<AppIconButton icon="i-lucide-x" :label="t('preview.close')" @click="emit('close')" />
					</div>
				</header>

				<div class="relative flex-1 min-h-0 bg-elevated">
					<div v-if="loadError" class="absolute inset-0 grid place-items-center p-6">
						<UAlert color="error" variant="subtle" :title="t('fileDetail.loadError')" :description="loadError" class="max-w-md" />
					</div>
					<template v-else-if="file">
						<div v-if="kind === 'image'" class="absolute inset-0 flex items-center justify-center p-4 sm:p-10">
							<img :key="file.id" :src="file.contentUrl" :alt="file.name" class="max-h-full max-w-full min-h-0 min-w-0 object-contain">
						</div>
						<div v-else-if="kind === 'video'" class="absolute inset-0 flex items-center justify-center p-4 sm:p-10">
							<video :key="file.id" :src="file.contentUrl" :poster="file.thumbnailUrl ?? undefined" controls preload="metadata" class="max-h-full max-w-full min-h-0 min-w-0">
								<track v-if="captions" :key="captions.src" kind="captions" :src="captions.src" :srclang="captions.srclang" :label="t('transcription.transcript.captions')" default>
							</video>
						</div>
						<div v-else-if="kind === 'pdf'" class="absolute inset-0">
							<FilesPdfViewer :key="file.id" :url="file.contentUrl" />
						</div>
						<div v-else-if="kind === 'document'" class="absolute inset-0 overflow-auto">
							<FilesDocumentViewer :key="file.id" :file="file" :text-url="documentTextUrl(file)" />
						</div>
						<div v-else-if="kind === 'audio'" class="absolute inset-0 grid place-items-center p-6">
							<div class="w-full max-w-lg flex flex-col items-center gap-4 text-muted">
								<img v-if="file.thumbnailUrl" :key="`cover-${file.id}`" :src="file.thumbnailUrl" alt="" class="max-h-[50vh] max-w-full rounded-lg shadow-sm">
								<UIcon v-else name="i-lucide-file-audio" class="size-12" />
								<audio :key="file.id" :src="file.contentUrl" controls preload="metadata" class="w-full">
									<track v-if="captions" :key="captions.src" kind="captions" :src="captions.src" :srclang="captions.srclang" :label="t('transcription.transcript.captions')" default>
								</audio>
							</div>
						</div>
						<div v-else-if="kind === 'text'" class="absolute inset-0 overflow-auto p-4 sm:p-8">
							<div v-if="textLoading" class="h-full grid place-items-center">
								<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin motion-reduce:animate-none text-muted" />
							</div>
							<template v-else-if="text !== null">
								<pre class="mx-auto max-w-5xl min-h-full rounded-md border border-default bg-default p-4 text-code whitespace-pre-wrap break-words [font-variant-ligatures:none]" data-testid="preview-text">{{ text }}</pre>
								<p v-if="file.size > textBytes" class="mx-auto max-w-5xl mt-3 text-meta text-muted">
									{{ t('preview.truncated', { size: formatBytes(textBytes) }) }}
								</p>
							</template>
						</div>
						<div v-if="kind === 'none' || (kind === 'text' && !textLoading && text === null)" class="absolute inset-0 grid place-items-center p-6">
							<UEmpty
								:icon="fileIcon(file.mimeType)"
								:title="t('preview.none')"
								:description="file.mimeType"
								:actions="[{ label: t('fileDetail.download'), icon: 'i-lucide-download', color: 'neutral', variant: 'outline', to: `${file.contentUrl}?download=1`, external: true }]"
							/>
						</div>
					</template>
					<div v-else class="absolute inset-0 grid place-items-center">
						<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin motion-reduce:animate-none text-muted" />
					</div>

					<AppIconButton
						v-if="previous" icon="i-lucide-chevron-left" variant="outline" size="lg"
						class="absolute start-2 sm:start-4 top-1/2 -translate-y-1/2 rounded-full bg-default/90 shadow-sm"
						:label="t('preview.previous')" data-testid="preview-previous" @click="emit('navigate', previous.id)"
					/>
					<AppIconButton
						v-if="next" icon="i-lucide-chevron-right" variant="outline" size="lg"
						class="absolute end-2 sm:end-4 top-1/2 -translate-y-1/2 rounded-full bg-default/90 shadow-sm"
						:label="t('preview.next')" data-testid="preview-next" @click="emit('navigate', next.id)"
					/>
				</div>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

type PreviewFile = Pick<FileItem, 'id' | 'name' | 'mimeType' | 'size' | 'contentUrl' | 'createdAt'> & Parameters<typeof documentTextUrl>[0] & { thumbnailUrl?: string | null, hasTranscript?: boolean, attachments?: { provenance: { source: string } }[] }

const props = defineProps<{ id: string, items: PreviewFile[] }>()
const emit = defineEmits<{ navigate: [id: string], close: [], details: [id: string] }>()

const { t } = useI18n()
const textBytes = 256 * 1024

const fetched = ref<PreviewFile | null>(null)
const loadError = ref<string | null>(null)
const index = computed(() => props.items.findIndex(i => i.id === props.id))
const file = computed(() => props.items[index.value] ?? (fetched.value?.id === props.id ? fetched.value : null))
const kind = computed(() => file.value ? previewKind(file.value.mimeType) : 'none')
const text = ref<string | null>(null)
const textLoading = ref(false)
const mayHaveTranscript = computed(() => {
	const f = file.value
	if (!f) return false
	if (f.hasTranscript !== undefined) return f.hasTranscript
	return f.attachments ? f.attachments.some(isTranscriptAttachment) : true
})
const { captions } = useFileTranscript(() => file.value?.id, () => (kind.value === 'video' || kind.value === 'audio') && mayHaveTranscript.value)

watch(() => props.id, async (id) => {
	loadError.value = null
	if (index.value >= 0 || fetched.value?.id === id) return
	try {
		fetched.value = (await Api.getFile({ path: { id } })).data as FileDetail
	}
	catch (e) {
		if (props.id === id) loadError.value = problemMessage(e)
	}
}, { immediate: true })

watch(() => file.value && kind.value === 'text' ? file.value : null, async (f) => {
	text.value = null
	if (!f) return
	textLoading.value = true
	const value = await textSnippet(f.id, f.contentUrl, textBytes, f.mimeType)
	if (file.value?.id === f.id) {
		text.value = value
		textLoading.value = false
	}
}, { immediate: true })

onMounted(() => window.addEventListener('keydown', onKey))
onBeforeUnmount(() => window.removeEventListener('keydown', onKey))

const previous = computed(() => index.value > 0 ? props.items[index.value - 1] : null)
const next = computed(() => index.value >= 0 && index.value < props.items.length - 1 ? props.items[index.value + 1] : null)

const stage = ref<HTMLElement>()
function focusStage(e: Event) {
	e.preventDefault()
	stage.value?.focus()
}

function onKey(e: KeyboardEvent) {
	if (e.defaultPrevented || e.altKey || e.ctrlKey || e.metaKey) return
	if ((e.target as HTMLElement | null)?.closest('video, audio, input, textarea, [role="menu"]')) return
	if (e.key === 'ArrowLeft' && previous.value) emit('navigate', previous.value.id)
	else if (e.key === 'ArrowRight' && next.value) emit('navigate', next.value.id)
	else return
	e.preventDefault()
}
</script>
