<script setup lang="ts">
const props = defineProps<{ kind: 'step' | 'trigger', workflowKind: string, anchor?: { x: number, y: number } | null }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const { t } = useI18n()

const reference = computed(() => {
  const at = props.anchor
  if (!at) return undefined
  return { getBoundingClientRect: () => DOMRect.fromRect({ x: at.x, y: at.y, width: 0, height: 0 }) }
})

function pick(node: NodeItem) {
  emit('pick', node)
  open.value = false
}
</script>

<template>
  <UPopover
    v-if="reference"
    v-model:open="open"
    :reference="reference"
    :content="{ side: 'right', align: 'start', sideOffset: 12, collisionPadding: 12 }"
    :ui="{ content: 'w-96 max-w-[calc(100vw-2rem)]' }"
  >
    <template #content>
      <AutomationsNodePickerList :kind="kind" :workflow-kind="workflowKind" class="h-[26rem]" @pick="pick" />
    </template>
  </UPopover>
  <UModal v-else v-model:open="open" :title="t(kind === 'trigger' ? 'automations.picker.triggerTitle' : 'automations.picker.title')" :ui="{ content: 'sm:max-w-xl', body: 'p-0 sm:p-0' }">
    <template #body>
      <AutomationsNodePickerList :kind="kind" :workflow-kind="workflowKind" class="h-[28rem]" @pick="pick" />
    </template>
  </UModal>
</template>
