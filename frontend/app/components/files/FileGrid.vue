<template>
	<UContextMenu :open="menu.open.value" :items="menu.items.value" @update:open="menu.setOpen">
		<div ref="root" class="min-w-0" @contextmenu.capture="menu.onContextMenu" @pointerdown.capture="menu.onPointerDown">
			<UScrollArea
				ref="area"
				v-slot="{ item }"
				:items="items"
				:virtualize="{ getScrollElement: () => scroller ?? null, scrollMargin, lanes: columns, gap, estimateSize: cardHeight, skipMeasurement: true, getItemKey: i => items[i]!.key, overscan: 3 }"
				:style="narrow ? undefined : { width: `${width}px` }"
				class="max-w-full"
				data-testid="file-list"
			>
				<div v-if="item.job" :aria-label="t('files.uploading', { name: item.job.name })" aria-busy="true" data-testid="file-processing">
					<div class="rounded-lg border border-dashed border-accented overflow-hidden bg-default">
						<div class="relative aspect-[4/3] overflow-hidden bg-elevated/60 grid place-items-center">
							<UIcon name="i-lucide-loader-circle" class="size-8 text-dimmed animate-spin motion-reduce:animate-none" />
							<UProgress :model-value="Math.round(item.job.progress * 100)" size="2xs" class="absolute inset-x-0 bottom-0" :ui="{ base: 'rounded-none' }" />
						</div>
						<div class="h-14 px-3 flex flex-col justify-center border-t border-default">
							<p class="truncate text-muted" :title="item.job.name">
								{{ item.job.name }}
							</p>
							<p class="text-meta text-dimmed tabular-nums">
								{{ formatBytes(item.job.size) }} · {{ t('uploads.status.uploading') }}
							</p>
						</div>
					</div>
				</div>
				<div v-else-if="item.file" :data-menu-file="item.file.id" class="group relative">
					<button
						type="button" class="relative w-full text-start rounded-lg border overflow-hidden bg-default transition-[border-color,box-shadow] focus-visible:outline-3 select-none"
						:class="isSelected(item.file.id) ? 'border-primary' : 'border-default hover:border-accented hover:shadow-md'"
						:aria-current="selectedId === item.file.id || undefined"
						:aria-pressed="isSelected(item.file.id)"
						:data-file-id="item.file.id"
						draggable="true"
						data-testid="file-card"
						@dragstart="emit('drag', $event, item.file)"
						@click="emit('open', $event, item.file)"
					>
						<div class="relative aspect-[4/3] overflow-hidden">
							<FilesFileThumb :file="item.file" />
							<FilesAutomationBadge v-if="item.file.automation" :status="item.file.automation" overlay class="absolute top-2 end-2" />
						</div>
						<div class="h-14 px-3 flex items-center gap-2 border-t border-default">
							<div class="min-w-0 flex-1">
								<p class="truncate text-default" :class="{ 'text-highlighted font-medium': isSelected(item.file.id) }" :title="item.file.name">
									{{ item.file.name }}
								</p>
								<FilesSearchSnippet v-if="hasMatchReasons(item.file)" :matches="item.file.matches!" />
								<p v-else-if="locations.get(item.file.id)" class="text-meta text-muted tabular-nums truncate" :title="locations.get(item.file.id)!.full" data-testid="file-location">
									{{ locations.get(item.file.id)!.label }} · {{ formatBytes(item.file.size) }}
								</p>
								<p v-else class="text-meta text-muted tabular-nums truncate">
									{{ formatBytes(item.file.size) }} · <AppTime :value="item.file.createdAt" format="day" />
								</p>
							</div>
							<UIcon
								:name="accessStatus[item.file.shareUrl ? 'shared' : 'private'].icon" class="size-4 shrink-0 text-muted"
								:aria-label="t(item.file.shareUrl ? 'files.shared' : 'files.private')" role="img"
							/>
						</div>
					</button>

					<UCheckbox
						:model-value="isSelected(item.file.id)"
						:aria-label="t('bulk.selectFile', { name: item.file.name })"
						class="absolute top-1 start-1 z-10"
						:class="isSelected(item.file.id) || multi ? '' : 'pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:focus-within:opacity-100'"
						:ui="{
							base: 'relative size-6 ring-0 bg-transparent before:absolute before:inset-1 before:rounded-sm before:bg-default before:shadow-xs before:ring before:ring-inset before:ring-accented',
							indicator: 'relative size-4 m-1 rounded-sm',
						}"
						data-testid="file-check"
						@click.capture="shift = $event.shiftKey"
						@update:model-value="check(item.file.id)"
					/>
				</div>
			</UScrollArea>
		</div>
	</UContextMenu>
</template>

<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'
import type { Virtualizer } from '@tanstack/vue-virtual'

const props = defineProps<{
	files: FileItem[]
	processing: UploadJob[]
	isSelected: (id: string) => boolean
	selectedId: string | null
	multi: boolean
	scroller?: HTMLElement
	locations: Map<string, FileLocation | null>
	fileMenu: (file: FileItem) => ContextMenuItem[][]
}>()
const emit = defineEmits<{
	open: [event: MouseEvent, file: FileItem]
	check: [id: string, shift: boolean]
	drag: [event: DragEvent, file: FileItem]
}>()
const { t } = useI18n()

let shift = false

const cardWidth = 220
const gap = 12
const root = ref<HTMLElement>()
const area = ref<{ virtualizer?: Virtualizer<HTMLElement, Element> }>()
const available = ref(0)
const narrow = ref(false)
const columns = computed(() => narrow.value ? 2 : Math.max(1, Math.floor((available.value + gap) / (cardWidth + gap))))
const laneWidth = computed(() => narrow.value ? Math.max(0, (available.value - gap) / 2) : cardWidth)
const width = computed(() => columns.value * cardWidth + (columns.value - 1) * gap)
const cardHeight = computed(() => Math.round(laneWidth.value * 3 / 4) + 59)
const scrollMargin = useScrollMargin(() => root.value, () => props.scroller)

const menu = useFileContextMenu(() => props.files, f => props.fileMenu(f))

const items = computed(() => [
	...props.processing.map(job => ({ key: `job-${job.id}`, job, file: undefined })),
	...props.files.map(file => ({ key: file.id, job: undefined, file })),
])

let observer: ResizeObserver | undefined
let query: MediaQueryList | undefined
function measure() {
	available.value = root.value?.clientWidth ?? 0
	narrow.value = !query?.matches
}
onMounted(() => {
	query = window.matchMedia('(min-width: 640px)')
	query.addEventListener('change', measure)
	observer = new ResizeObserver(measure)
	if (root.value) observer.observe(root.value)
	measure()
})
onBeforeUnmount(() => {
	observer?.disconnect()
	query?.removeEventListener('change', measure)
})

function indexOf(id: string) {
	const i = props.files.findIndex(f => f.id === id)
	return i < 0 ? -1 : i + props.processing.length
}

function find(id: string) {
	return root.value?.querySelector<HTMLElement>(`[data-file-id="${CSS.escape(id)}"]`) ?? null
}

defineExpose({
	find,
	step(id: string, key: string) {
		const next = gridStep(indexOf(id), key, columns.value, items.value.length)
		return next === null ? null : items.value[next]!.file?.id ?? null
	},
	async reveal(id: string) {
		const i = indexOf(id)
		if (i < 0) return null
		area.value?.virtualizer?.scrollToIndex(i)
		return waitForElement(() => find(id))
	},
})

function hasMatchReasons(f: FileItem) {
	return !!f.matches?.some(m => m.kind !== 'name')
}

function check(id: string) {
	emit('check', id, shift)
	shift = false
}
</script>
