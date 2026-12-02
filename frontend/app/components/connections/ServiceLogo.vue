<script setup lang="ts">
withDefaults(defineProps<{ logo?: string | null, size?: 'sm' | 'md' | 'lg', plain?: boolean }>(), { logo: 'i-lucide-plug', size: 'md' })
</script>

<template>
  <UIcon v-if="plain" :name="logo || 'i-lucide-plug'" class="size-6 shrink-0 text-highlighted" aria-hidden="true" />
  <span
    v-else
    class="inline-flex items-center justify-center shrink-0 rounded-md bg-elevated text-highlighted"
    :class="{ 'size-6': size === 'sm', 'size-8': size === 'md', 'size-10': size === 'lg' }"
    aria-hidden="true"
  >
    <UIcon :name="logo || 'i-lucide-plug'" :class="{ 'size-3.5': size === 'sm', 'size-4.5': size === 'md', 'size-5': size === 'lg' }" />
  </span>
</template>
