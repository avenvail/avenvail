<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const { tags, refresh } = useTags()
const loadError = ref<unknown>(null)
const loaded = ref(false)

async function load() {
  try {
    await refresh()
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
  finally {
    loaded.value = true
  }
}
await load()

type Action = { kind: 'rename' | 'merge' | 'delete', tag: Tag }
const action = ref<Action | null>(null)
const actionOpen = computed({
  get: () => !!action.value,
  set: (v) => { if (!v) action.value = null },
})
const newName = ref('')
const mergeInto = ref<string | undefined>()
const actionError = ref<string | null>(null)
const takenBy = ref<Tag | null>(null)
const busy = ref(false)

function start(kind: Action['kind'], tag: Tag) {
  action.value = { kind, tag }
  newName.value = tag.name
  mergeInto.value = undefined
  actionError.value = null
  takenBy.value = null
}

const mergeOptions = computed(() => tags.value
  .filter(tag => tag.id !== action.value?.tag.id)
  .map(tag => ({ label: tag.name, value: tag.id })))

function menu(tag: Tag) {
  return [[
    { label: t('tags.rename'), icon: 'i-lucide-pencil', onSelect: () => start('rename', tag) },
    { label: t('tags.merge'), icon: 'i-lucide-merge', disabled: tags.value.length < 2, onSelect: () => start('merge', tag) },
  ], [
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => start('delete', tag) },
  ]]
}

async function submit() {
  const current = action.value
  if (!current) return
  busy.value = true
  actionError.value = null
  takenBy.value = null
  try {
    if (current.kind === 'rename') {
      await api(`/api/v1/tags/${current.tag.id}`, { method: 'PATCH', body: { name: newName.value } })
      toast.add({ title: t('tags.renamed'), description: newName.value.trim(), color: 'success', icon: 'i-lucide-check' })
    }
    else if (current.kind === 'merge') {
      const target = tags.value.find(tag => tag.id === mergeInto.value)
      if (!target) return
      await api(`/api/v1/tags/${current.tag.id}/merge`, { method: 'POST', body: { into: target.id } })
      toast.add({ title: t('tags.merged', { from: current.tag.name, into: target.name }), color: 'success', icon: 'i-lucide-check' })
    }
    else {
      await api(`/api/v1/tags/${current.tag.id}`, { method: 'DELETE' })
      toast.add({ title: t('tags.deleted'), description: current.tag.name, color: 'success', icon: 'i-lucide-check' })
    }
    action.value = null
    await load()
  }
  catch (e) {
    actionError.value = problemMessage(e)
    if (current.kind === 'rename' && (e as { status?: number }).status === 409) {
      const normalized = newName.value.trim().toLocaleUpperCase()
      takenBy.value = tags.value.find(tag => tag.id !== current.tag.id && tag.name.toLocaleUpperCase() === normalized) ?? null
    }
  }
  finally {
    busy.value = false
  }
}

function mergeInsteadOfRename() {
  const current = action.value
  const target = takenBy.value
  if (!current || !target) return
  start('merge', current.tag)
  mergeInto.value = target.id
}

const titles = { rename: 'tags.renameTitle', merge: 'tags.mergeTitle', delete: 'tags.deleteTitle' } as const
</script>

<template>
  <section class="space-y-4">
    <AppSectionHeader :title="t('tags.title')" :description="t('tags.intro')" />

    <UAlert v-if="loadError" color="error" variant="subtle" :title="t('tags.loadError')" :description="problemMessage(loadError)" />
    <UEmpty v-else-if="loaded && tags.length === 0" icon="i-lucide-tags" :title="t('tags.emptyTitle')" :description="t('tags.emptyDescription')" />
    <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="tag-list">
      <li v-for="tag in tags" :key="tag.id" class="flex items-center gap-3 px-3 py-2">
        <UIcon name="i-lucide-tag" class="size-4 shrink-0 text-muted" />
        <span class="font-medium text-highlighted truncate min-w-0">{{ tag.name }}</span>
        <NuxtLink :to="{ path: '/', query: { q: `tag:${quoteSearchValue(tag.name)}` } }" class="text-meta text-muted hover:text-highlighted tabular-nums whitespace-nowrap">
          {{ t('tags.fileCount', { n: tag.fileCount }, tag.fileCount) }}
        </NuxtLink>
        <UDropdownMenu :items="menu(tag)" :content="{ align: 'end' }">
          <UButton icon="i-lucide-ellipsis-vertical" color="neutral" variant="ghost" size="sm" class="ms-auto" :aria-label="t('tags.actionsFor', { name: tag.name })" />
        </UDropdownMenu>
      </li>
    </ul>

    <UModal v-model:open="actionOpen" :title="action ? t(titles[action.kind], { name: action.tag.name }) : ''">
      <template #body>
        <form id="tag-action-form" class="space-y-3" @submit.prevent="submit">
          <UFormField v-if="action?.kind === 'rename'" :label="t('tags.name')" :error="actionError ?? undefined">
            <UInput v-model="newName" autofocus maxlength="50" class="w-full" />
          </UFormField>
          <template v-else-if="action?.kind === 'merge'">
            <p class="text-muted">
              {{ t('tags.mergeHelp', { name: action.tag.name }) }}
            </p>
            <UFormField :label="t('tags.mergeInto')" :error="actionError ?? undefined">
              <USelectMenu v-model="mergeInto" :items="mergeOptions" value-key="value" :placeholder="t('tags.chooseTag')" class="w-full" />
            </UFormField>
          </template>
          <template v-else-if="action">
            <p class="text-muted">
              {{ t('tags.deleteHelp', { n: action.tag.fileCount }, action.tag.fileCount) }}
            </p>
            <UAlert v-if="actionError" color="error" variant="subtle" :title="actionError" />
          </template>
          <UAlert v-if="takenBy" color="neutral" variant="subtle" icon="i-lucide-merge" :title="t('tags.mergeSuggestion', { name: takenBy.name })">
            <template #actions>
              <UButton size="xs" color="neutral" variant="outline" @click="mergeInsteadOfRename">
                {{ t('tags.mergeInstead') }}
              </UButton>
            </template>
          </UAlert>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="action = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton
            type="submit" form="tag-action-form" :loading="busy"
            :color="action?.kind === 'delete' ? 'error' : 'primary'"
            :disabled="action?.kind === 'rename' ? !newName.trim() : action?.kind === 'merge' ? !mergeInto : false"
          >
            {{ action?.kind === 'rename' ? t('tags.rename') : action?.kind === 'merge' ? t('tags.merge') : t('tags.deleteConfirm') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
