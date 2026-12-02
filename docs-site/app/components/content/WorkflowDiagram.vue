<script setup lang="ts">
export interface DiagramStep {
  name: string
  summary?: string
  icon?: string
  trigger?: boolean
  branches?: { label: string, steps?: DiagramStep[] }[]
}

const props = defineProps<{ steps: DiagramStep[], label?: string }>()
</script>

<template>
  <figure class="not-prose my-8 overflow-x-auto rounded-md border border-default bg-muted px-4 py-6">
    <WorkflowDiagramSteps :steps="props.steps" :aria-label="props.label || 'Workflow diagram'" />
    <figcaption v-if="props.label" class="mt-4 text-center text-sm text-muted">
      {{ props.label }}
    </figcaption>
  </figure>
</template>
