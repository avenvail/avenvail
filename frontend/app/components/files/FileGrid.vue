<template>
	<ul class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,220px)]" data-testid="file-list">
		<li v-for="job in processing" :key="`job-${job.id}`" :aria-label="t('files.uploading', { name: job.name })" aria-busy="true" data-testid="file-processing">
			<div class="rounded-lg border border-dashed border-accented overflow-hidden bg-default">
				<div class="relative aspect-[4/3] overflow-hidden bg-elevated/60 grid place-items-center">
					<UIcon name="i-lucide-loader-circle" class="size-8 text-dimmed animate-spin motion-reduce:animate-none" />
					<UProgress :model-value="Math.round(job.progress * 100)" size="2xs" class="absolute inset-x-0 bottom-0" :ui="{ base: 'rounded-none' }" />
				</div>
				<div class="h-14 px-3 flex flex-col justify-center border-t border-default">
					<p class="truncate text-muted" :title="job.name">
						{{ job.name }}
					</p>
					<p class="text-meta text-dimmed tabular-nums">
						{{ formatBytes(job.size) }} · {{ t('uploads.status.uploading') }}
					</p>
				</div>
			</div>
		</li>
		<li v-for="f in files" :key="f.id" class="group relative">
			<UContextMenu :items="fileMenu(f)">
				<button
					type="button" class="relative w-full text-start rounded-lg border overflow-hidden bg-default transition-[border-color,box-shadow] focus-visible:outline-3 select-none"
					:class="isSelected(f.id) ? 'border-primary' : 'border-default hover:border-accented hover:shadow-md'"
					:aria-current="selectedId === f.id || undefined"
					:aria-pressed="isSelected(f.id)"
					:data-file-id="f.id"
					draggable="true"
					data-testid="file-card"
					@dragstart="emit('drag', $event, f)"
					@click="emit('open', $event, f)"
				>
					<div class="relative aspect-[4/3] overflow-hidden">
						<FilesFileThumb :file="f" />
						<FilesAutomationBadge v-if="f.automation" :status="f.automation" overlay class="absolute top-2 end-2" />
					</div>
					<div class="h-14 px-3 flex items-center gap-2 border-t border-default">
						<div class="min-w-0 flex-1">
							<p class="truncate text-default" :class="{ 'text-highlighted font-medium': isSelected(f.id) }" :title="f.name">
								{{ f.name }}
							</p>
							<FilesSearchSnippet v-if="hasMatchReasons(f)" :matches="f.matches!" />
							<p v-else-if="locations.get(f.id)" class="text-meta text-muted tabular-nums truncate" :title="locations.get(f.id)!.full" data-testid="file-location">
								{{ locations.get(f.id)!.label }} · {{ formatBytes(f.size) }}
							</p>
							<p v-else class="text-meta text-muted tabular-nums truncate">
								{{ formatBytes(f.size) }} · {{ formatDay(f.createdAt) }}
							</p>
						</div>
						<UIcon
							:name="accessStatus[f.shareUrl ? 'shared' : 'private'].icon" class="size-4 shrink-0 text-muted"
							:aria-label="t(f.shareUrl ? 'files.shared' : 'files.private')" role="img"
						/>
					</div>
				</button>
			</UContextMenu>
			<UCheckbox
				:model-value="isSelected(f.id)"
				:aria-label="t('bulk.selectFile', { name: f.name })"
				class="absolute top-1 start-1 z-10"
				:class="isSelected(f.id) || multi ? '' : 'pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:focus-within:opacity-100'"
				:ui="{
					base: 'relative size-6 ring-0 bg-transparent before:absolute before:inset-1 before:rounded-sm before:bg-default before:shadow-xs before:ring before:ring-inset before:ring-accented',
					indicator: 'relative size-4 m-1 rounded-sm',
				}"
				data-testid="file-check"
				@click.capture="shift = $event.shiftKey"
				@update:model-value="check(f.id)"
			/>
		</li>
	</ul>
</template>

<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'

defineProps<{
	files: FileItem[]
	processing: UploadJob[]
	isSelected: (id: string) => boolean
	selectedId: string | null
	multi: boolean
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

function hasMatchReasons(f: FileItem) {
	return !!f.matches?.some(m => m.kind !== 'name')
}

function check(id: string) {
	emit('check', id, shift)
	shift = false
}
</script>
