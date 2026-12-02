<script setup lang="ts">
import type { TocLink } from '@nuxt/content'

const props = defineProps<{ links: TocLink[] }>()
const open = ref(false)
const route = useRoute()
const active = useActiveHeading(() => props.links)

watch(() => route.hash, () => { open.value = false })
</script>

<template>
  <UCollapsible v-model:open="open" class="sticky top-(--ui-header-height) z-10 -mx-4 sm:-mx-6 border-b border-default bg-default/90 backdrop-blur-sm px-4 sm:px-6">
    <UButton
      color="neutral"
      variant="link"
      block
      class="h-11 justify-between px-0 text-sm font-semibold"
      trailing-icon="i-lucide-chevron-down"
      :ui="{ trailingIcon: ['transition-transform motion-reduce:transition-none', open ? 'rotate-180' : ''] }"
    >
      On this page
    </UButton>

    <template #content>
      <nav aria-label="On this page" class="max-h-[60dvh] overflow-y-auto pb-4">
        <DocsTocList :links="links" :active="active" />
      </nav>
    </template>
  </UCollapsible>
</template>
