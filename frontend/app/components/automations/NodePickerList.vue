<script setup lang="ts">
const props = defineProps<{ kind: 'step' | 'trigger', workflowKind: string }>()
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const { t, te } = useI18n()
const catalogue = useWorkflowNodes()
const category = ref<string | null>(null)

const available = computed(() => catalogue.nodes.value.filter(n => n.latest
  && (props.kind === 'trigger'
    ? n.kind === 'trigger' && n.workflowKind === props.workflowKind
    : n.kind !== 'trigger' && (!n.workflowKind || n.workflowKind === props.workflowKind) && (!n.workflowKinds || n.workflowKinds.includes(props.workflowKind)))))

const categories = computed(() => {
  const used = new Set(available.value.map(n => n.category))
  const known = (nodeCategories as readonly string[]).filter(c => used.has(c))
  return [...known, ...[...used].filter(c => !known.includes(c))]
})

function categoryLabel(id: string) {
  return te(`automations.categories.${id}`) ? t(`automations.categories.${id}`) : id
}

const groups = computed(() => categories.value
  .filter(c => !category.value || c === category.value)
  .map(c => ({
    id: c,
    label: categoryLabel(c),
    items: available.value.filter(n => n.category === c).map(n => ({
      label: catalogue.nodeName(n),
      description: catalogue.nodeDescription(n),
      keywords: catalogue.nodeKeywords(n),
      suffix: n.pluginId.startsWith('tessra.') || n.pluginId === 'tessra' ? undefined : n.pluginId,
      icon: n.icon || 'i-lucide-puzzle',
      onSelect: () => emit('pick', n),
    })),
  }))
  .filter(g => g.items.length))
</script>

<template>
  <div class="flex flex-col min-h-0" data-testid="node-picker">
    <div v-if="categories.length > 2" class="flex flex-wrap gap-1 px-2 pt-2" role="group" :aria-label="t('automations.picker.categories')">
      <UButton
        size="xs"
        :color="category === null ? 'primary' : 'neutral'"
        :variant="category === null ? 'soft' : 'ghost'"
        :aria-pressed="category === null"
        @click="category = null"
      >
        {{ t('automations.picker.all') }}
      </UButton>
      <UButton
        v-for="c in categories"
        :key="c"
        size="xs"
        :color="category === c ? 'primary' : 'neutral'"
        :variant="category === c ? 'soft' : 'ghost'"
        :aria-pressed="category === c"
        @click="category = category === c ? null : c"
      >
        {{ categoryLabel(c) }}
      </UButton>
    </div>
    <UCommandPalette
      :groups="groups"
      :placeholder="t(kind === 'trigger' ? 'automations.picker.searchTriggers' : 'automations.picker.search')"
      :fuse="{ fuseOptions: { keys: ['label', 'description', 'keywords'], threshold: 0.35 } }"
      class="flex-1 min-h-0"
      :ui="{ itemDescription: 'line-clamp-1' }"
    >
      <template #empty>
        <p class="py-6 text-center text-muted">
          {{ t('automations.picker.none') }}
        </p>
      </template>
    </UCommandPalette>
  </div>
</template>
