<script setup lang="ts">
const props = defineProps<{ node: NodeItem }>()
const { t } = useI18n()
const catalogue = useWorkflowNodes()
const guide = computed(() => catalogue.guide(props.node))
const rows = computed(() => guide.value
  ? [
      { key: 'does', icon: 'i-lucide-target', text: guide.value.does },
      { key: 'reads', icon: 'i-lucide-arrow-down-to-line', text: guide.value.reads },
      { key: 'returns', icon: 'i-lucide-arrow-up-from-line', text: guide.value.returns },
    ]
  : [])
</script>

<template>
  <dl v-if="rows.length" class="grid gap-3 sm:grid-cols-3" data-testid="step-guide">
    <div v-for="row in rows" :key="row.key" class="space-y-1">
      <dt class="flex items-center gap-1.5 text-xs font-medium text-muted">
        <UIcon :name="row.icon" class="size-3.5" />
        {{ t(`automations.guide.${row.key}`) }}
      </dt>
      <dd class="text-sm text-default">
        {{ row.text }}
      </dd>
    </div>
  </dl>
</template>
