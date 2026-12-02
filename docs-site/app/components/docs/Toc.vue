<script setup lang="ts">
import type { TocLink } from '@nuxt/content'

const props = defineProps<{ links: TocLink[] }>()
const active = useActiveHeading(() => props.links)
const root = useTemplateRef<HTMLElement>('root')

watch(active, () => nextTick(() => {
  const container = root.value?.closest<HTMLElement>('[data-toc-scroll]')
  const link = root.value?.querySelector<HTMLElement>('[aria-current="location"]')
  if (!container || !link) return
  const top = link.getBoundingClientRect().top - container.getBoundingClientRect().top + container.scrollTop
  if (top < container.scrollTop + 48 || top > container.scrollTop + container.clientHeight - 96)
    container.scrollTo({ top: top - container.clientHeight / 3 })
}))
</script>

<template>
  <nav ref="root" aria-labelledby="toc-title">
    <p id="toc-title" class="mb-3 text-sm font-semibold text-highlighted">
      On this page
    </p>
    <DocsTocList :links="links" :active="active" />
  </nav>
</template>
