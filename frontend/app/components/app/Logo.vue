<script setup lang="ts">
defineProps<{ wordmark?: boolean }>()
</script>

<template>
  <span class="inline-flex items-center gap-2">
    <svg viewBox="0 0 24 24" class="size-5 shrink-0 text-primary" fill="currentColor" aria-hidden="true">
      <rect x="2" y="15" width="7" height="7" rx="1.5" />
      <rect x="8.5" y="8.5" width="7" height="7" rx="1.5" />
      <rect x="15" y="2" width="7" height="7" rx="1.5" />
    </svg>
    <span v-if="wordmark" class="text-base font-semibold tracking-tight text-highlighted lowercase">avenvail</span>
  </span>
</template>
