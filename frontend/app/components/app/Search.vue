<script setup lang="ts">
import type { CommandPaletteGroup, CommandPaletteItem } from '@nuxt/ui'

const { t } = useI18n()
const settings = useSettingsNav()
const searchTerm = ref('')
const term = ref('')
let timer: ReturnType<typeof setTimeout> | undefined
watch(searchTerm, (v) => {
  clearTimeout(timer)
  timer = setTimeout(() => { term.value = v.trim() }, 200)
})
const results = ref<FileItem[]>([])
const loading = ref(false)
let seq = 0

watch(term, async (q) => {
  const mine = ++seq
  if (!q) {
    results.value = []
    return
  }
  loading.value = true
  try {
    const page = await api<FilePage>('/api/v1/files', { query: { q, limit: 8 } })
    if (mine === seq) results.value = page.items
  }
  catch {
    if (mine === seq) results.value = []
  }
  finally {
    if (mine === seq) loading.value = false
  }
})

const { folders, path } = useFolders()
const folderResults = computed(() => {
  const q = term.value.toLocaleLowerCase()
  return q ? folders.value.filter(f => f.name.toLocaleLowerCase().includes(q)).slice(0, 6) : []
})

const { tags, refresh: refreshTags } = useTags()
let tagsLoaded = false
watch(term, (q) => {
  if (q && !tagsLoaded) {
    tagsLoaded = true
    refreshTags().catch(() => { tagsLoaded = false })
  }
})
const tagResults = computed(() => {
  const q = term.value.toLocaleLowerCase()
  return q ? tags.value.filter(tag => tag.name.toLocaleLowerCase().includes(q)).slice(0, 6) : []
})

const groups = computed<CommandPaletteGroup<CommandPaletteItem>[]>(() => [
  ...(folderResults.value.length
    ? [{
        id: 'folders',
        label: t('search.folders'),
        ignoreFilter: true,
        items: folderResults.value.map(f => ({
          label: f.name,
          suffix: path(f.parentId).map(p => p.name).join(' / ') || undefined,
          icon: 'i-lucide-folder',
          to: { path: '/', query: { folder: f.id } },
        })),
      }]
    : []),
  ...(tagResults.value.length
    ? [{
        id: 'tags',
        label: t('search.tags'),
        ignoreFilter: true,
        items: tagResults.value.map(tag => ({
          label: tag.name,
          suffix: t('tags.fileCount', { n: tag.fileCount }, tag.fileCount),
          icon: 'i-lucide-tag',
          to: { path: '/', query: { tag: tag.id } },
        })),
      }]
    : []),
  ...(term.value
    ? [{
        id: 'files',
        label: t('search.files'),
        ignoreFilter: true,
        items: results.value.map(f => ({
          label: f.name,
          suffix: formatBytes(f.size),
          icon: fileIcon(f.mimeType),
          to: { path: '/', query: { file: f.id, preview: f.id } },
        })),
      }]
    : []),
  {
    id: 'pages',
    label: t('search.pages'),
    items: [
      { label: t('nav.files'), icon: 'i-lucide-files', to: '/' },
      { label: t('nav.shares'), icon: 'i-lucide-link', to: '/shares' },
      { label: t('nav.trash'), icon: 'i-lucide-trash-2', to: '/trash' },
      ...settings.value.flatMap(g => g.items.map(i => ({ ...i, suffix: `${t('nav.settings')} · ${g.label}` }))),
    ],
  },
])
</script>

<template>
  <UDashboardSearch
    v-model:search-term="searchTerm"
    :groups="groups"
    :loading="loading"
    :title="t('search.button')"
    :description="t('search.description')"
    :placeholder="t('search.placeholder')"
    :fuse="{ resultLimit: 12 }"
  >
    <template #empty="{ searchTerm: q }">
      {{ loading ? t('search.searching') : t('search.empty', { q }) }}
    </template>
  </UDashboardSearch>
</template>
