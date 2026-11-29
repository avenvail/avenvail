<script setup lang="ts">
const props = defineProps<{ title: string, description?: string, currentId?: string | null, blocked?: Set<string>, busy?: boolean, createIn?: string | null }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ select: [folderId: string | null], create: [name: string] }>()

const { t } = useI18n()
const { children, path, folders, byId } = useFolders()
const query = ref('')
watch(open, (v) => { if (v) query.value = '' })

const canCreate = computed(() => props.createIn !== undefined)
const createName = computed(() => {
  const name = query.value.trim()
  if (!canCreate.value || !name) return null
  const taken = children(props.createIn ?? null).some(f => f.name.toLocaleLowerCase() === name.toLocaleLowerCase())
  return taken ? null : name
})
const createParent = computed(() => props.createIn ? byId.value.get(props.createIn)?.name ?? t('files.title') : t('files.title'))

function onEnter() {
  if (createName.value && !props.busy) emit('create', createName.value)
}

interface Row { id: string | null, name: string, depth: number, hint: string | null }

const rows = computed<Row[]>(() => {
  const q = query.value.trim().toLocaleLowerCase()
  if (q) {
    return folders.value
      .filter(f => f.name.toLocaleLowerCase().includes(q))
      .map(f => ({ id: f.id, name: f.name, depth: 0, hint: [t('files.title'), ...path(f.parentId).map(p => p.name)].join(' / ') }))
  }
  const result: Row[] = [{ id: null, name: t('files.title'), depth: 0, hint: null }]
  const walk = (parentId: string | null, depth: number) => {
    for (const f of children(parentId)) {
      result.push({ id: f.id, name: f.name, depth, hint: null })
      walk(f.id, depth + 1)
    }
  }
  walk(null, 1)
  return result
})

function reason(row: Row) {
  if (row.id === props.currentId) return t('move.current')
  if (row.id && props.blocked?.has(row.id)) return t('move.intoItself')
  return null
}
</script>

<template>
  <UModal v-model:open="open" :title="title" :description="description" :ui="{ description: 'truncate', body: 'p-0 sm:p-0' }">
    <template #body>
      <div class="p-4 pb-2">
        <UInput
          v-model="query" icon="i-lucide-search" class="w-full" autofocus
          :placeholder="t(canCreate ? 'move.searchOrCreate' : 'move.search')" :aria-label="t(canCreate ? 'move.searchOrCreate' : 'move.search')"
          @keydown.enter.prevent="onEnter"
        />
      </div>
      <ul class="max-h-80 overflow-y-auto px-2 pb-2" :aria-label="t('move.destinations')" data-testid="move-destinations">
        <li v-if="createName">
          <button
            type="button"
            class="w-full flex items-center gap-2 rounded-md px-2 py-1.5 text-start disabled:cursor-not-allowed enabled:hover:bg-elevated focus-visible:outline-2 focus-visible:outline-primary"
            :disabled="busy"
            data-testid="move-create"
            @click="emit('create', createName)"
          >
            <UIcon name="i-lucide-folder-plus" class="size-4 shrink-0 text-muted" />
            <span class="min-w-0 flex-1">
              <span class="block truncate">{{ t('move.create', { name: createName }) }}</span>
              <span class="block truncate text-meta text-muted">{{ t('move.createIn', { name: createParent }) }}</span>
            </span>
            <UKbd value="enter" class="shrink-0" />
          </button>
        </li>
        <li v-for="row in rows" :key="row.id ?? 'root'">
          <button
            type="button"
            class="w-full flex items-center gap-2 rounded-md px-2 py-1.5 text-start disabled:cursor-not-allowed enabled:hover:bg-elevated focus-visible:outline-2 focus-visible:outline-primary"
            :style="{ paddingInlineStart: `${0.5 + row.depth * 1.25}rem` }"
            :disabled="!!reason(row) || busy"
            :aria-describedby="reason(row) ? `move-reason-${row.id ?? 'root'}` : undefined"
            @click="emit('select', row.id)"
          >
            <UIcon :name="row.id ? 'i-lucide-folder' : 'i-lucide-files'" class="size-4 shrink-0 text-muted" />
            <span class="min-w-0 flex-1">
              <span class="block truncate" :class="{ 'text-muted': reason(row) }">{{ row.name }}</span>
              <span v-if="row.hint" class="block truncate text-meta text-muted">{{ row.hint }}</span>
            </span>
            <span v-if="reason(row)" :id="`move-reason-${row.id ?? 'root'}`" class="text-meta text-muted shrink-0">{{ reason(row) }}</span>
          </button>
        </li>
        <li v-if="rows.length === 0 && !createName" class="px-2 py-6 text-center text-muted">
          {{ t('move.noMatches') }}
        </li>
      </ul>
    </template>
  </UModal>
</template>
