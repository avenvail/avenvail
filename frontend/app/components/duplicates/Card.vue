<template>
	<button
		type="button"
		class="group/card w-full text-start rounded-xl border border-default bg-default p-3 transition-[border-color,box-shadow] hover:border-accented hover:shadow-md focus-visible:outline-3"
		:aria-label="t('duplicates.review', { name: group.preview.name, n: group.count }, group.count)"
		:data-sha="group.sha256"
		data-testid="duplicate-card"
		@click="emit('open')"
	>
		<div class="relative pt-2.5">
			<div
				class="absolute inset-x-5 top-0 h-8 rounded-lg border border-default bg-elevated/50 transition-transform motion-reduce:transition-none group-hover/card:-translate-y-0.5"
				aria-hidden="true"
			/>
			<div
				class="absolute inset-x-2.5 top-1.25 h-8 rounded-lg border border-default bg-elevated transition-transform motion-reduce:transition-none group-hover/card:-translate-y-px"
				aria-hidden="true"
			/>
			<div class="relative aspect-[4/3] rounded-lg border border-default overflow-hidden shadow-xs">
				<FilesFileThumb :file="group.preview" />
				<UBadge
					color="neutral" variant="solid" size="lg" icon="i-lucide-copy"
					:label="String(group.count)"
					class="absolute top-2 end-2 tabular-nums shadow-sm"
					aria-hidden="true"
					data-testid="copy-count"
				/>
			</div>
		</div>
		<div class="pt-3 px-0.5 min-w-0">
			<p class="truncate text-highlighted font-medium" :title="group.preview.name">
				{{ group.preview.name }}
			</p>
			<p class="text-meta text-muted tabular-nums truncate">
				{{ t('duplicates.each', { size: formatBytes(group.size) }) }}
			</p>
			<p class="text-meta text-highlighted tabular-nums truncate" data-testid="recoverable">
				{{ t('duplicates.recoverable', { size: formatBytes(group.wasted) }) }}
			</p>
		</div>
	</button>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ group: Api.DuplicateGroup }>()
const emit = defineEmits<{ open: [] }>()
const { t } = useI18n()
</script>
