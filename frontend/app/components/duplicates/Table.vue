<template>
	<div class="border border-default rounded-md overflow-x-auto">
		<table class="w-full" data-testid="duplicate-table">
			<thead class="text-muted text-meta bg-muted">
				<tr class="border-b border-default">
					<th class="text-start font-medium px-3 py-2">
						{{ t('files.column.name') }}
					</th>
					<th class="text-end font-medium px-3 py-2">
						{{ t('duplicates.column.copies') }}
					</th>
					<th class="text-end font-medium px-3 py-2 hidden sm:table-cell">
						{{ t('duplicates.column.size') }}
					</th>
					<th class="text-end font-medium px-3 py-2">
						{{ t('duplicates.column.recoverable') }}
					</th>
				</tr>
			</thead>
			<tbody class="divide-y divide-default">
				<tr
					v-for="group in groups" :key="group.sha256"
					class="h-14 cursor-pointer hover:bg-elevated/50"
					:data-sha="group.sha256"
					data-testid="duplicate-row"
					@click="emit('open', group)"
				>
					<td class="px-3 py-2 max-w-0 w-full">
						<button
							type="button" class="flex items-center gap-3 min-w-0 w-full text-start focus-visible:outline-3 rounded-sm"
							:aria-label="t('duplicates.review', { name: group.preview.name, n: group.count }, group.count)"
							@click.stop="emit('open', group)"
						>
							<span class="relative size-10 shrink-0 rounded-md border border-default overflow-hidden">
								<FilesFileThumb :file="group.preview" compact />
							</span>
							<span class="truncate text-highlighted" :title="group.preview.name">{{ group.preview.name }}</span>
						</button>
					</td>
					<td class="px-3 py-2 text-end tabular-nums whitespace-nowrap">
						{{ group.count }}
					</td>
					<td class="px-3 py-2 text-end tabular-nums whitespace-nowrap text-muted hidden sm:table-cell">
						{{ formatBytes(group.size) }}
					</td>
					<td class="px-3 py-2 text-end tabular-nums whitespace-nowrap text-highlighted">
						{{ formatBytes(group.wasted) }}
					</td>
				</tr>
			</tbody>
		</table>
	</div>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ groups: Api.DuplicateGroup[] }>()
const emit = defineEmits<{ open: [group: Api.DuplicateGroup] }>()
const { t } = useI18n()
</script>
