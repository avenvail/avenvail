<script setup lang="ts">
defineProps<{ wordmark?: boolean }>()
</script>

<template>
  <span class="inline-flex items-center gap-2">
    <svg viewBox="0 0 64 64" class="size-6 shrink-0 text-(--t-logo)" fill="currentColor" aria-hidden="true">
      <path d="M7 51L25 13L43 51H34L25 29L15 51Z" />
      <path d="M34 13L45 35L56 13H64L45 54L27 13Z" opacity=".65" />
    </svg>
    <span v-if="wordmark" class="text-base font-semibold tracking-tight text-highlighted lowercase">avenvail</span>
  </span>
</template>
