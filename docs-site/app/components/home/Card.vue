<script setup lang="ts">
defineProps<{ title: string, description: string, icon?: string, to: string, compact?: boolean }>()
</script>

<template>
  <ULink
    :to="to"
    class="group flex gap-3 rounded-md border border-default bg-default p-4 transition-colors hover:bg-elevated/50 hover:border-accented focus-visible:outline-2 focus-visible:outline-primary"
    :class="compact ? 'items-start' : 'flex-col'"
  >
    <span v-if="icon" class="inline-flex size-8 shrink-0 items-center justify-center rounded-md bg-elevated text-highlighted group-hover:text-primary transition-colors">
      <UIcon :name="icon" class="size-4" />
    </span>
    <span class="min-w-0">
      <span class="block font-medium text-highlighted group-hover:text-primary transition-colors">{{ title }}</span>
      <span class="mt-0.5 block text-sm text-muted text-pretty">{{ description }}</span>
    </span>
  </ULink>
</template>
