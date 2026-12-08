<template>
	<UTooltip :text="group.preview.name" :delay-duration="400" :content="{ side: 'bottom', align: 'start' }">
		<button
			type="button"
			class="group/card w-full text-start rounded-xl p-2 transition-colors hover:bg-elevated/70 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
			:aria-label="t('duplicates.review', { name: group.preview.name, n: group.count }, group.count)"
			:data-sha="group.sha256"
			data-testid="duplicate-card"
			@click="emit('open')"
		>
			<div class="relative pe-2 pb-2">
				<div
					class="absolute inset-0 start-2 top-2 rounded-lg border border-accented bg-muted transition-transform motion-reduce:transition-none group-hover/card:translate-x-0.5 group-hover/card:translate-y-0.5"
					aria-hidden="true"
					data-testid="stack-layer"
				/>
				<div
					class="absolute start-1 top-1 end-1 bottom-1 rounded-lg border border-accented bg-elevated transition-transform motion-reduce:transition-none group-hover/card:translate-x-px group-hover/card:translate-y-px"
					aria-hidden="true"
					data-testid="stack-layer"
				/>
				<div class="relative aspect-[4/3] rounded-lg border border-default overflow-hidden shadow-xs">
					<FilesFileThumb :file="group.preview" />
				</div>
			</div>
			<div class="pt-2.5 px-0.5 min-w-0">
				<p class="line-clamp-2 min-h-10 leading-5 break-words text-highlighted font-medium" data-testid="card-name">
					{{ group.preview.name }}
				</p>
				<p class="mt-0.5 text-meta text-muted tabular-nums truncate" data-testid="card-meta">
					{{ t('duplicates.copies', group.count) }} · {{ t('duplicates.recoverable', { size: formatBytes(group.wasted) }) }}
				</p>
			</div>
		</button>
	</UTooltip>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ group: Api.DuplicateGroup }>()
const emit = defineEmits<{ open: [] }>()
const { t } = useI18n()
</script>
