<template>
	<UContextMenu :open="menu.open.value" :items="menu.items.value" @update:open="menu.setOpen">
		<div class="shrink-0 border border-default rounded-md overflow-x-auto" @contextmenu.capture="menu.onContextMenu" @pointerdown.capture="menu.onPointerDown">
			<table class="w-full" data-testid="file-list">
				<thead class="text-muted text-meta text-start bg-muted">
					<tr class="border-b border-default">
						<th class="w-px ps-3 py-2">
							<UCheckbox
								:model-value="selectedCount > 0 && files.every(f => isSelected(f.id)) ? true : selectedCount > 0 ? 'indeterminate' : false"
								:aria-label="t('bulk.selectAll')"
								data-testid="select-all"
								@update:model-value="emit('toggleAll')"
							/>
						</th>
						<th class="text-start font-medium px-3 py-2">
							{{ t('files.column.name') }}
						</th>
						<th v-if="showLocation" class="text-start font-medium px-3 py-2 hidden sm:table-cell">
							{{ t('files.column.location') }}
						</th>
						<th v-else class="text-start font-medium px-3 py-2 hidden sm:table-cell">
							{{ t('files.column.type') }}
						</th>
						<th class="text-end font-medium px-3 py-2">
							{{ t('files.column.size') }}
						</th>
						<th class="text-start font-medium px-3 py-2 hidden xl:table-cell">
							{{ t('files.column.tags') }}
						</th>
						<th class="text-start font-medium px-3 py-2 hidden md:table-cell">
							{{ t('files.column.uploaded') }}
						</th>
						<th class="text-start font-medium px-3 py-2">
							{{ t('files.column.access') }}
						</th>
					</tr>
				</thead>
				<tbody ref="body" class="divide-y divide-default">
					<tr v-if="padding.before" aria-hidden="true" :style="{ height: `${padding.before}px` }">
						<td colspan="7" class="p-0" />
					</tr>
					<tr
						v-for="{ index, file: f } in visible"
						:key="f.id"
						:ref="measure"
						:data-menu-file="f.id"
						:data-index="index"
						class="h-12 cursor-pointer select-none" :class="isSelected(f.id) ? 'bg-elevated' : 'hover:bg-elevated/50'" :aria-current="selectedId === f.id || undefined"
						draggable="true" @dragstart="emit('drag', $event, f)" @click="emit('open', $event, f)"
					>
						<td class="w-px ps-3 py-2" @click.stop>
							<UCheckbox
								:model-value="isSelected(f.id)"
								:aria-label="t('bulk.selectFile', { name: f.name })"
								data-testid="file-check"
								@click.capture="shift = $event.shiftKey"
								@update:model-value="check(f.id)"
							/>
						</td>
						<td class="px-3 py-2 max-w-0 min-w-40 w-1/2">
							<button type="button" class="flex items-center gap-2 min-w-0 w-full text-start focus-visible:outline-2 focus-visible:outline-primary rounded-sm" :data-file-id="f.id" :aria-pressed="isSelected(f.id)" @click.stop="emit('open', $event, f)">
								<UIcon :name="fileIcon(f.mimeType)" class="size-4 shrink-0 text-muted" />
								<span v-if="hasMatchReasons(f)" class="min-w-0 flex-1">
									<span class="block truncate" :title="f.name">{{ f.name }}</span>
									<FilesSearchSnippet :matches="f.matches!" />
								</span>
								<span v-else class="truncate" :title="f.name">{{ f.name }}</span>
								<FilesAutomationBadge v-if="f.automation" :status="f.automation" />
							</button>
						</td>
						<td v-if="showLocation" class="px-3 py-2 text-muted hidden sm:table-cell truncate max-w-48" :title="locations.get(f.id)?.full">
							{{ locations.get(f.id)?.label }}
						</td>
						<td v-else class="px-3 py-2 text-muted hidden sm:table-cell truncate max-w-48">
							{{ f.mimeType }}
						</td>
						<td class="px-3 py-2 text-end tabular-nums whitespace-nowrap">
							{{ formatBytes(f.size) }}
						</td>
						<td class="px-3 py-2 hidden xl:table-cell max-w-56">
							<div class="flex flex-wrap gap-1">
								<NuxtLink
									v-for="tag in f.tags.slice(0, 3)" :key="tag.id" :to="{ path: '/', query: { ...(folderId ? { folder: folderId } : {}), q: `tag:${quoteSearchValue(tag.name)}` } }"
									class="max-w-full rounded-md focus-visible:outline-2 focus-visible:outline-primary" @click.stop
								>
									<UBadge size="sm" color="neutral" variant="outline" class="max-w-full hover:bg-elevated">
										<span class="truncate">{{ tag.name }}</span>
									</UBadge>
								</NuxtLink>
								<span v-if="f.tags.length > 3" class="text-meta text-muted">+{{ f.tags.length - 3 }}</span>
							</div>
						</td>
						<td class="px-3 py-2 text-muted hidden md:table-cell whitespace-nowrap tabular-nums">
							<AppTime :value="f.createdAt" />
						</td>
						<td class="px-3 py-2">
							<UBadge size="sm" color="neutral" variant="subtle" :icon="accessStatus[f.shareUrl ? 'shared' : 'private'].icon">
								{{ f.shareUrl ? t('files.shared') : t('files.private') }}
							</UBadge>
						</td>
					</tr>
					<tr v-if="padding.after" aria-hidden="true" :style="{ height: `${padding.after}px` }">
						<td colspan="7" class="p-0" />
					</tr>
				</tbody>
			</table>
		</div>
	</UContextMenu>
</template>

<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'
import { useVirtualizer } from '@tanstack/vue-virtual'

const props = defineProps<{
	files: FileItem[]
	isSelected: (id: string) => boolean
	selectedCount: number
	selectedId: string | null
	showLocation: boolean
	locations: Map<string, FileLocation | null>
	folderId: string | null
	fileMenu: (file: FileItem) => ContextMenuItem[][]
	scroller?: HTMLElement
}>()
const emit = defineEmits<{
	open: [event: MouseEvent, file: FileItem]
	check: [id: string, shift: boolean]
	drag: [event: DragEvent, file: FileItem]
	toggleAll: []
}>()
const { t } = useI18n()

let shift = false

const menu = useFileContextMenu(() => props.files, f => props.fileMenu(f))
const body = ref<HTMLElement>()
const scrollMargin = useScrollMargin(() => body.value, () => props.scroller)
const virtualizer = useVirtualizer(computed(() => ({
	count: props.files.length,
	getScrollElement: () => props.scroller ?? null,
	estimateSize: () => 48,
	overscan: 10,
	scrollMargin: scrollMargin.value,
	getItemKey: (i: number) => props.files[i]!.id,
})))
const rows = computed(() => virtualizer.value.getVirtualItems())
const visible = computed(() => rows.value.map(row => ({ index: row.index, file: props.files[row.index]! })))
const padding = computed(() => {
	const first = rows.value[0]
	const last = rows.value.at(-1)
	if (!first || !last) return { before: 0, after: 0 }
	return {
		before: Math.max(0, first.start - scrollMargin.value),
		after: Math.max(0, virtualizer.value.getTotalSize() - (last.end - scrollMargin.value)),
	}
})

function measure(el: unknown) {
	virtualizer.value.measureElement(el instanceof Element ? el : null)
}

function find(id: string) {
	return body.value?.querySelector<HTMLElement>(`[data-file-id="${CSS.escape(id)}"]`) ?? null
}

defineExpose({
	find,
	step(id: string, key: string) {
		const next = gridStep(props.files.findIndex(f => f.id === id), key, 1, props.files.length)
		return next === null ? null : props.files[next]!.id
	},
	async reveal(id: string) {
		const i = props.files.findIndex(f => f.id === id)
		if (i < 0) return null
		virtualizer.value.scrollToIndex(i)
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
