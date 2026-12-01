<script setup lang="ts">
const props = defineProps<{
  prefKey?: string
  title?: string
  help?: string
  summary?: string
  collapsible?: boolean
  configured?: boolean
  errors?: number
  reveal?: boolean
  anchor?: string
  flat?: boolean
}>()
const { t } = useI18n()
const prefs = useSectionPrefs()
const contentId = useId()

const open = ref(props.prefKey ? prefs.get(props.prefKey) ?? !!props.configured : !!props.configured)

watch(() => props.configured, (now, before) => {
  if (now && !before && props.prefKey && prefs.get(props.prefKey) === undefined) open.value = true
})

watch(() => props.reveal && (props.errors ?? 0) > 0, (show) => {
  if (show) open.value = true
}, { immediate: true })

function toggle() {
  open.value = !open.value
  if (props.prefKey) prefs.set(props.prefKey, open.value)
}

defineExpose({ open: () => { open.value = true } })
</script>

<template>
  <section
    v-if="flat"
    :id="anchor"
    class="border-t border-default first:border-t-0 px-6 py-5 space-y-4 scroll-mt-2"
    :aria-labelledby="title ? `${contentId}-title` : undefined"
    :data-testid="prefKey ? `section-${prefKey.split(':').pop()}` : undefined"
    data-open="true"
  >
    <div v-if="title || help" class="space-y-1">
      <h3 v-if="title" :id="`${contentId}-title`" class="flex items-center gap-2 text-sm font-semibold text-highlighted">
        {{ title }}
        <UIcon v-if="errors" name="i-lucide-circle-alert" class="size-4 text-error" :aria-label="t('automations.inspector.sectionErrors', errors)" />
      </h3>
      <p v-if="help" class="text-sm text-muted max-w-prose">
        {{ help }}
      </p>
    </div>
    <slot />
  </section>
  <section v-else class="border-t border-default first:border-t-0" :data-testid="prefKey ? `section-${prefKey.split(':').pop()}` : undefined" :data-open="!collapsible || open">
    <div v-if="collapsible" class="flex items-center">
      <button
        type="button"
        class="flex-1 min-w-0 flex items-center gap-2 px-4 py-3 text-start hover:bg-elevated/50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
        :aria-expanded="open"
        :aria-controls="contentId"
        data-testid="section-toggle"
        @click="toggle"
      >
        <UIcon name="i-lucide-chevron-right" class="size-4 shrink-0 text-dimmed transition-transform" :class="{ 'rotate-90': open }" />
        <span class="text-sm font-medium text-highlighted shrink-0">{{ title }}</span>
        <span v-if="!open && summary" class="min-w-0 flex-1 truncate text-sm text-muted text-end" data-testid="section-summary">{{ summary }}</span>
        <UIcon v-if="errors" name="i-lucide-circle-alert" class="size-4 shrink-0 text-error ms-auto" :aria-label="t('automations.inspector.sectionErrors', errors)" />
      </button>
      <UTooltip v-if="help" :text="help" :ui="{ content: 'max-w-72 h-auto whitespace-normal py-1.5' }">
        <UIcon name="i-lucide-circle-help" class="size-3.5 text-dimmed me-4" />
      </UTooltip>
    </div>
    <div v-else-if="title" class="flex items-center gap-1 px-4 pt-4">
      <h3 class="text-xs font-medium uppercase tracking-wide text-muted">
        {{ title }}
      </h3>
      <UTooltip v-if="help" :text="help" :ui="{ content: 'max-w-72 h-auto whitespace-normal py-1.5' }">
        <UIcon name="i-lucide-circle-help" class="size-3.5 text-dimmed" />
      </UTooltip>
    </div>
    <div v-show="!collapsible || open" :id="contentId" class="px-4 pb-4 space-y-4" :class="collapsible || title ? 'pt-1' : 'pt-4'">
      <slot />
    </div>
  </section>
</template>
