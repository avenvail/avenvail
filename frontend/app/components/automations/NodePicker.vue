<script setup lang="ts">
const props = defineProps<{ kind: 'step' | 'trigger', workflowKind: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const { t, te } = useI18n()
const catalogue = useWorkflowNodes()

const groups = computed(() => {
  const nodes = catalogue.nodes.value.filter(n => n.latest
    && (props.kind === 'trigger' ? n.kind === 'trigger' && n.workflowKind === props.workflowKind : n.kind !== 'trigger'))
  const categories = [...nodeCategories as readonly string[], ...new Set(nodes.map(n => n.category).filter(c => !(nodeCategories as readonly string[]).includes(c)))]
  return categories
    .map(category => ({
      id: category,
      label: te(`automations.categories.${category}`) ? t(`automations.categories.${category}`) : category,
      items: nodes.filter(n => n.category === category).map(n => ({
        label: catalogue.nodeName(n),
        description: catalogue.nodeDescription(n),
        suffix: n.pluginId,
        icon: n.icon || 'i-lucide-puzzle',
        onSelect: () => {
          emit('pick', n)
          open.value = false
        },
      })),
    }))
    .filter(g => g.items.length)
})
</script>

<template>
  <UModal v-model:open="open" :title="t(kind === 'trigger' ? 'automations.picker.triggerTitle' : 'automations.picker.title')" :ui="{ content: 'sm:max-w-xl', body: 'p-0 sm:p-0' }">
    <template #body>
      <UCommandPalette
        :groups="groups"
        :placeholder="t('automations.picker.search')"
        :fuse="{ fuseOptions: { keys: ['label', 'description'] } }"
        class="h-96"
        data-testid="node-picker"
      >
        <template #empty>
          <p class="py-6 text-center text-muted">
            {{ t('automations.picker.none') }}
          </p>
        </template>
      </UCommandPalette>
    </template>
  </UModal>
</template>
