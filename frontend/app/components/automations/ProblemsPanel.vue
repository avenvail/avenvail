<script setup lang="ts">
const props = defineProps<{ issues: ValidationIssue[], strict: boolean, sourceLabel: (source: string) => string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ select: [issue: ValidationIssue] }>()
const { t } = useI18n()

const incomplete = (i: ValidationIssue) => i.code === 'setting_required'
const invalid = computed(() => props.issues.filter(i => i.severity === 'error' && !incomplete(i)))
const unset = computed(() => props.issues.filter(incomplete))
const warnings = computed(() => props.issues.filter(i => i.severity === 'warning'))
const unsetSteps = computed(() => new Set(unset.value.map(i => i.stepId)).size)
const ordered = computed(() => [...invalid.value, ...unset.value, ...warnings.value])

function look(issue: ValidationIssue) {
  if (incomplete(issue)) return { icon: 'i-lucide-circle-dashed', class: props.strict ? 'text-error' : 'text-muted', kind: t('automations.problems.incomplete') }
  if (issue.severity === 'error') return { icon: 'i-lucide-circle-alert', class: 'text-error', kind: t('automations.issues.error') }
  return { icon: 'i-lucide-triangle-alert', class: 'text-warning', kind: t('automations.issues.warning') }
}

function where(issue: ValidationIssue) {
  if (issue.stepId) return props.sourceLabel(issue.stepId)
  return issue.path?.startsWith('/options') ? t('automations.settings.title') : t('automations.issues.workflow')
}
</script>

<template>
  <section class="shrink-0 border-t border-default bg-default" :aria-label="t('automations.problems.title')" data-testid="problems">
    <button
      type="button"
      class="w-full flex items-center gap-3 px-3 h-9 text-sm text-start hover:bg-elevated/50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
      :aria-expanded="open"
      data-testid="problems-toggle"
      @click="open = !open"
    >
      <UIcon :name="open ? 'i-lucide-chevron-down' : 'i-lucide-chevron-up'" class="size-4 text-muted" />
      <span class="font-medium text-highlighted">{{ t('automations.problems.title') }}</span>
      <span v-if="!issues.length" class="flex items-center gap-1 text-muted" data-testid="no-issues">
        <UIcon name="i-lucide-check" class="size-4 text-success" />
        {{ t('automations.issues.none') }}
      </span>
      <span v-else class="flex items-center gap-3 text-muted min-w-0 truncate" data-testid="problems-count">
        <span v-if="invalid.length" class="flex items-center gap-1">
          <UIcon name="i-lucide-circle-alert" class="size-4 text-error" />{{ t('automations.issues.errors', invalid.length) }}
        </span>
        <span v-if="unset.length" class="flex items-center gap-1">
          <UIcon name="i-lucide-circle-dashed" class="size-4" :class="strict ? 'text-error' : 'text-muted'" />{{ t('automations.problems.unset', unsetSteps) }}
        </span>
        <span v-if="warnings.length" class="flex items-center gap-1">
          <UIcon name="i-lucide-triangle-alert" class="size-4 text-warning" />{{ t('automations.issues.warnings', warnings.length) }}
        </span>
      </span>
    </button>
    <ul v-if="open && ordered.length" class="max-h-48 overflow-y-auto border-t border-default py-1" data-testid="problem-list">
      <li v-for="(issue, i) in ordered" :key="i">
        <button
          type="button"
          class="w-full flex items-start gap-2 px-3 py-1.5 text-start text-sm hover:bg-elevated/50 focus-visible:bg-elevated/50 focus-visible:outline-none"
          data-testid="problem"
          @click="emit('select', issue)"
        >
          <UIcon :name="look(issue).icon" class="size-4 shrink-0 mt-0.5" :class="look(issue).class" />
          <span class="sr-only">{{ look(issue).kind }}</span>
          <span class="font-medium text-highlighted shrink-0">{{ where(issue) }}</span>
          <span class="min-w-0 text-muted">{{ issue.message }}</span>
        </button>
      </li>
    </ul>
  </section>
</template>
