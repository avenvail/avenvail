<script setup lang="ts">
import type { DiagramStep } from './WorkflowDiagram.vue'

defineProps<{ steps: DiagramStep[] }>()
</script>

<template>
  <ol class="flex flex-col items-center">
    <li v-for="(step, index) in steps" :key="index" class="flex flex-col items-center">
      <div v-if="index > 0" class="h-5 w-px bg-(--ui-border-accented)" aria-hidden="true" />
      <div class="flex w-60 max-w-full items-start gap-2.5 rounded-md border bg-default px-3 py-2" :class="step.trigger ? 'border-primary/50' : 'border-default'">
        <span class="mt-0.5 inline-flex size-6 shrink-0 items-center justify-center rounded-sm bg-elevated" :class="step.trigger ? 'text-primary' : 'text-muted'">
          <UIcon :name="step.icon || (step.trigger ? 'i-lucide-zap' : 'i-lucide-box')" class="size-3.5" />
        </span>
        <span class="min-w-0">
          <span class="block text-sm font-medium text-highlighted">
            {{ step.name }}<span v-if="step.trigger" class="sr-only"> (trigger)</span>
          </span>
          <span v-if="step.summary" class="block text-xs text-muted text-pretty">{{ step.summary }}</span>
        </span>
      </div>

      <div v-if="step.branches?.length" class="flex flex-col items-center">
        <div class="h-5 w-px bg-(--ui-border-accented)" aria-hidden="true" />
        <ul class="flex items-start">
          <li
            v-for="branch in step.branches"
            :key="branch.label"
            class="relative flex flex-col items-center px-2 before:absolute before:top-0 before:start-0 before:end-0 before:h-px before:bg-(--ui-border-accented) first:before:start-1/2 last:before:end-1/2 only:before:hidden"
          >
            <div class="h-4 w-px bg-(--ui-border-accented)" aria-hidden="true" />
            <span class="rounded-full border border-default bg-default px-2 py-0.5 text-xs font-medium text-toned">{{ branch.label }}</span>
            <template v-if="branch.steps?.length">
              <div class="h-3 w-px bg-(--ui-border-accented)" aria-hidden="true" />
              <WorkflowDiagramSteps :steps="branch.steps" />
            </template>
            <span v-else class="mt-2 text-xs text-dimmed">Nothing runs</span>
          </li>
        </ul>
      </div>
    </li>
  </ol>
</template>
