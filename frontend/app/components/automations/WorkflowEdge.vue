<script setup lang="ts">
import { BaseEdge, EdgeLabelRenderer, getBezierPath, type EdgeProps } from '@vue-flow/core'

const props = defineProps<EdgeProps<{ insertable: boolean }>>()
const emit = defineEmits<{ insert: [id: string, event: MouseEvent] }>()
const { t } = useI18n()
const hovered = inject<Ref<string | null>>('workflow-hovered-edge', ref(null))

const path = computed(() => getBezierPath(props))
const visible = computed(() => props.selected || hovered.value === props.id)
</script>

<template>
  <BaseEdge :id="id" :path="path[0]" :marker-end="markerEnd" :style="style" :interaction-width="24" />
  <EdgeLabelRenderer v-if="data?.insertable">
    <div
      class="nodrag nopan absolute pointer-events-auto transition-opacity"
      :class="visible ? 'opacity-100' : 'opacity-0 focus-within:opacity-100'"
      :style="{ transform: `translate(-50%, -50%) translate(${path[1]}px, ${path[2]}px)` }"
      @mouseenter="hovered = id"
      @mouseleave="hovered = null"
    >
      <UButton
        icon="i-lucide-plus"
        size="xs"
        color="neutral"
        variant="outline"
        class="rounded-full bg-default"
        :aria-label="t('automations.canvas.insert')"
        :data-testid="`insert-${source}-${target}`"
        @click.stop="(e: MouseEvent) => emit('insert', id, e)"
      />
    </div>
  </EdgeLabelRenderer>
</template>
