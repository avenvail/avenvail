<template>
	<UTooltip v-if="shown.length" :content="{ side: 'top', align: 'end' }" :ui="{ content: 'h-auto max-w-80 px-2.5 py-2' }">
		<span class="inline-flex shrink-0" role="img" tabindex="0" :aria-label="label" data-testid="step-problem-icon">
			<UIcon :name="errors ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'" class="size-4" :class="errors ? 'text-error' : 'text-warning'" />
		</span>
		<template #content>
			<ul class="space-y-1.5 text-xs whitespace-normal" data-testid="step-problem-list">
				<li v-for="(issue, i) in listed" :key="i" class="flex items-start gap-1.5">
					<UIcon :name="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'" class="size-3.5 shrink-0 mt-px" :class="issue.severity === 'error' ? 'text-error' : 'text-warning'" />
					<span><span class="sr-only">{{ t(issue.severity === 'error' ? 'automations.issues.error' : 'automations.issues.warning') }}: </span>{{ issue.message }}</span>
				</li>
				<li v-if="shown.length > listed.length" class="text-dimmed ps-5">
					{{ t('automations.issues.more', shown.length - listed.length) }}
				</li>
			</ul>
		</template>
	</UTooltip>
</template>

<script setup lang="ts">
const props = defineProps<{ issues: ValidationIssue[] }>()

const { t } = useI18n()

const shown = computed(() => [...props.issues.filter(i => i.code !== 'setting_required')]
	.sort((a, b) => (a.severity === 'error' ? 0 : 1) - (b.severity === 'error' ? 0 : 1)))
const listed = computed(() => shown.value.slice(0, 4))
const errors = computed(() => shown.value.filter(i => i.severity === 'error').length)
const warnings = computed(() => shown.value.length - errors.value)
const label = computed(() => [
	errors.value ? t('automations.issues.errors', errors.value) : '',
	warnings.value ? t('automations.issues.warnings', warnings.value) : '',
].filter(Boolean).join(', '))
</script>
