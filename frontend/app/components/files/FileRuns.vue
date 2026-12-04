<template>
	<ul class="flex flex-col gap-2" :aria-label="t('fileDetail.runs.label')" data-testid="file-runs">
		<li v-for="run in runs" :key="run.runId ?? `waiting-${run.createdAt}`" class="flex items-start gap-2 text-meta">
			<UIcon :name="runIcon(run).name" class="size-4 shrink-0 mt-0.5" :class="runIcon(run).class" />
			<div class="min-w-0 flex-1">
				<p class="truncate text-default">
					{{ run.workflowName ?? t('fileDetail.runs.starting') }}
				</p>
				<p v-if="run.runId" class="text-muted line-clamp-3">
					{{ t(`automations.runStates.${run.state}`) }}<template v-if="run.errorMessage && !isRunningState(run.state)">
						· <span class="break-words">{{ run.errorMessage }}</span>
					</template>
				</p>
			</div>
			<UButton v-if="run.runId" :to="`/automations/runs/${run.runId}`" size="xs" color="neutral" variant="link" class="px-0 shrink-0" data-testid="file-run-link">
				{{ t('fileDetail.runs.view') }}
			</UButton>
		</li>
	</ul>
</template>

<script setup lang="ts">
defineProps<{ runs: FileRunItem[] }>()
const { t } = useI18n()

function runIcon(run: FileRunItem) {
	if (isRunningState(run.state)) return { name: 'i-lucide-loader-circle', class: 'text-muted animate-spin motion-reduce:animate-none' }
	if (run.state === 'needs_attention') return { name: 'i-lucide-hand', class: 'text-warning' }
	return { name: 'i-lucide-circle-alert', class: 'text-error' }
}
</script>
