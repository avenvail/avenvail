<script setup lang="ts">
const props = defineProps<{ src?: string, name?: string, alt: string, caption?: string, width?: number, height?: number }>()
const open = ref(false)
const colorMode = useColorMode()

const light = computed(() => props.name ? `/screenshots/${props.name}-light.webp` : props.src!)
const dark = computed(() => props.name ? `/screenshots/${props.name}-dark.webp` : undefined)
const current = computed(() => dark.value && colorMode.value === 'dark' ? dark.value : light.value)
</script>

<template>
  <figure class="my-8">
    <UModal v-model:open="open" fullscreen :title="props.caption || props.alt" :ui="{ body: 'flex items-center justify-center bg-muted', title: 'text-sm font-medium' }">
      <button type="button" class="group relative block w-full cursor-zoom-in rounded-md focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary" :aria-label="`Enlarge: ${props.alt}`">
        <img :src="light" :alt="props.alt" :width="props.width" :height="props.height" loading="lazy" decoding="async" class="h-auto w-full rounded-md border border-default" :class="{ 'dark:hidden': dark }">
        <img v-if="dark" :src="dark" :alt="props.alt" :width="props.width" :height="props.height" loading="lazy" decoding="async" class="hidden h-auto w-full rounded-md border border-default dark:block">
        <span class="absolute end-2 top-2 inline-flex size-8 items-center justify-center rounded-md bg-default/90 text-muted opacity-0 transition-opacity group-hover:opacity-100 group-focus-visible:opacity-100" aria-hidden="true">
          <UIcon name="i-lucide-maximize-2" class="size-4" />
        </span>
      </button>

      <template #body>
        <img :src="current" :alt="props.alt" class="max-h-full max-w-full object-contain">
      </template>
    </UModal>
    <figcaption v-if="props.caption" class="mt-2 text-sm text-muted text-pretty">
      {{ props.caption }}
    </figcaption>
  </figure>
</template>
