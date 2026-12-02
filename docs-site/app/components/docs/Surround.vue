<script setup lang="ts">
import type { ContentNavigationItem } from '@nuxt/content'

defineProps<{ surround: (ContentNavigationItem | null)[] }>()
</script>

<template>
  <nav aria-label="Previous and next pages" class="grid gap-4 sm:grid-cols-2">
    <template v-for="(link, index) in surround" :key="index">
      <ULink
        v-if="link"
        :to="link.path"
        class="group flex flex-col gap-1 rounded-md border border-default px-4 py-3 transition-colors hover:bg-elevated/50 focus-visible:outline-2 focus-visible:outline-primary"
        :class="index === 1 ? 'sm:col-start-2 sm:items-end sm:text-end' : ''"
      >
        <span class="inline-flex items-center gap-1 text-sm text-muted">
          <UIcon v-if="index === 0" name="i-lucide-arrow-left" class="size-4" />
          {{ index === 0 ? 'Previous' : 'Next' }}
          <UIcon v-if="index === 1" name="i-lucide-arrow-right" class="size-4" />
        </span>
        <span class="font-medium text-highlighted group-hover:text-primary transition-colors">{{ link.title }}</span>
      </ULink>
    </template>
  </nav>
</template>
