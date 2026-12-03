<script setup lang="ts">
const props = defineProps<{ stem: string, extension: string, title: string }>()
const { repository } = useAppConfig()
const route = useRoute()

const links = computed(() => {
  const file = `docs-site/content/${props.stem}.${props.extension}`
  const issue = new URLSearchParams({
    title: `Docs: ${props.title}`,
    body: `Page: https://docs.avenvail.dev${route.path}\n\n`,
  })
  return [
    { label: 'Edit this page', icon: 'i-lucide-pencil', to: `${repository}/edit/main/${file}` },
    { label: 'Report an issue with this page', icon: 'i-lucide-circle-alert', to: `${repository}/issues/new?${issue}` },
    { label: 'View page source', icon: 'i-lucide-file-code', to: `${repository}/blob/main/${file}` },
  ]
})
</script>

<template>
  <ul class="space-y-1">
    <li v-for="link in links" :key="link.label">
      <ULink :to="link.to" target="_blank" class="group inline-flex items-start gap-2 py-1 text-sm/5 text-muted hover:text-highlighted rounded-sm focus-visible:outline-2 focus-visible:outline-primary">
        <UIcon :name="link.icon" class="size-4 mt-0.5 shrink-0" />
        <span>{{ link.label }}<span class="sr-only"> (opens in a new tab)</span></span>
      </ULink>
    </li>
  </ul>
</template>
