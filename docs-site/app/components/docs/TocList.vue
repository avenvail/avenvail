<script setup lang="ts">
import type { TocLink } from '@nuxt/content'

defineProps<{ links: TocLink[], active?: string, level?: number }>()
</script>

<template>
  <ul :class="level ? 'ms-3' : ''">
    <li v-for="link in links" :key="link.id">
      <a
        :href="`#${link.id}`"
        :aria-current="link.id === active ? 'location' : undefined"
        class="block py-1 text-sm/5 text-pretty rounded-sm transition-colors focus-visible:outline-2 focus-visible:outline-primary"
        :class="link.id === active ? 'text-primary font-medium' : 'text-muted hover:text-highlighted'"
      >
        {{ link.text }}
      </a>
      <DocsTocList v-if="link.children?.length" :links="link.children" :active="active" :level="(level ?? 0) + 1" />
    </li>
  </ul>
</template>
