<template>
	<div class="flex flex-col gap-5" data-testid="duplicate-panel">
		<div class="relative aspect-video rounded-lg border border-default overflow-hidden">
			<FilesFileThumb :file="group.preview" />
		</div>

		<div class="space-y-1">
			<p class="text-highlighted font-medium tabular-nums" data-testid="panel-summary">
				{{ t('duplicates.identical', group.count) }}
			</p>
			<p class="text-sm text-muted tabular-nums">
				{{ t('duplicates.each', { size: formatBytes(group.size) }) }} · {{ t('duplicates.recoverable', { size: formatBytes(group.wasted) }) }}
			</p>
		</div>

		<p class="flex gap-2 text-sm text-muted">
			<UIcon name="i-lucide-fingerprint" class="size-4 shrink-0 mt-0.5" />
			<span>{{ t('duplicates.exactMatch') }}</span>
		</p>

		<section class="space-y-2">
			<h3 class="text-sm font-medium text-highlighted">
				{{ t('duplicates.copiesHeading') }}
			</h3>
			<p class="text-meta text-muted">
				{{ t('duplicates.keepHelp') }}
			</p>
			<ul class="border border-default rounded-lg divide-y divide-default" data-testid="copy-list">
				<li
					v-for="(copy, i) in group.files" :key="copy.id"
					class="flex items-start gap-2 px-3 py-2.5"
					:class="{ 'bg-elevated/50': copy.id === keepId }"
					data-testid="copy-row"
				>
					<AppIconButton
						:icon="copy.id === keepId ? 'i-lucide-circle-check' : 'i-lucide-circle'"
						:color="copy.id === keepId ? 'primary' : 'neutral'"
						size="sm" class="-ms-1.5 shrink-0"
						:aria-pressed="copy.id === keepId"
						:label="t('duplicates.keepThis', { name: copy.name })"
						:disabled="busy"
						data-testid="keep-copy"
						@click="keepId = copy.id"
					/>
					<div class="min-w-0 flex-1 space-y-1">
						<div class="flex items-center gap-2 min-w-0">
							<NuxtLink :to="fileLocation(copy)" class="truncate text-default hover:text-highlighted hover:underline" :title="copy.name" data-testid="copy-name">
								{{ copy.name }}
							</NuxtLink>
							<UBadge v-if="i === 0" :label="t('duplicates.oldest')" color="neutral" variant="subtle" size="sm" class="shrink-0" />
							<UBadge v-if="copy.id === keepId" :label="t('duplicates.keeping')" color="primary" variant="subtle" size="sm" class="shrink-0" data-testid="keeping-badge" />
						</div>
						<p class="flex flex-wrap items-center gap-x-3 gap-y-0.5 text-meta text-muted">
							<span class="flex items-center gap-1 min-w-0">
								<UIcon :name="copy.folderId ? 'i-lucide-folder' : 'i-lucide-files'" class="size-3.5 shrink-0" />
								<span class="truncate">{{ folderName(copy.folderId) }}</span>
							</span>
							<span class="tabular-nums">{{ formatDate(copy.createdAt) }}</span>
							<span v-if="copy.shares" class="flex items-center gap-1" data-testid="copy-shared">
								<UIcon :name="accessStatus.shared.icon" class="size-3.5" />
								{{ t('duplicates.sharedLinks', copy.shares) }}
							</span>
							<span v-if="copy.fields || copy.attachments" class="flex items-center gap-1" data-testid="copy-metadata">
								<UIcon name="i-lucide-notebook-text" class="size-3.5" />
								{{ metadataLabel(copy) }}
							</span>
						</p>
						<div v-if="copy.tags.length" class="flex flex-wrap gap-1">
							<UBadge v-for="tag in copy.tags" :key="tag.id" :label="tag.name" color="neutral" variant="outline" size="sm" />
						</div>
					</div>
					<div class="flex shrink-0 -me-1">
						<AppIconButton
							icon="i-lucide-external-link" size="xs" :to="copy.contentUrl" target="_blank"
							:label="t('duplicates.openFile', { name: copy.name })"
						/>
						<AppIconButton
							icon="i-lucide-trash-2" size="xs"
							:disabled="busy"
							:label="t('duplicates.trashFile', { name: copy.name })"
							data-testid="trash-copy"
							@click="emit('trash', [copy])"
						/>
					</div>
				</li>
			</ul>
			<p v-if="group.count > group.files.length" class="text-meta text-muted">
				{{ t('duplicates.moreFiles', group.count - group.files.length) }}
			</p>
		</section>
	</div>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

const props = defineProps<{ group: Api.DuplicateGroup, busy?: boolean }>()
const emit = defineEmits<{ trash: [copies: Api.DuplicateCopy[]] }>()
const keepId = defineModel<string | null>('keep', { required: true })
const { t } = useI18n()
const { path } = useFolders()

watch(() => props.group, (group) => {
	if (!group.files.some(f => f.id === keepId.value)) keepId.value = group.files[0]?.id ?? null
}, { immediate: true })

function folderName(id: string | null) {
	const parts = path(id)
	return parts.length ? parts.map(p => p.name).join(' / ') : t('files.title')
}

function metadataLabel(copy: Api.DuplicateCopy) {
	return [
		copy.fields ? t('duplicates.fields', copy.fields) : null,
		copy.attachments ? t('duplicates.attachments', copy.attachments) : null,
	].filter(Boolean).join(' · ')
}
</script>
