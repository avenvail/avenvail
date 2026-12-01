<script setup lang="ts">
const props = defineProps<{ services: ConnectionService[] }>()
const emit = defineEmits<{ pick: [service: ConnectionService] }>()

const { t } = useI18n()
const { categoryName } = useConnections()

const query = ref('')
const category = ref<string | null>(null)
const input = useTemplateRef<{ inputRef: HTMLInputElement | null }>('input')

const categories = computed(() => {
  const ids = [...new Set(props.services.map(s => s.category))]
  return ids.sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))
})

function rank(id: string) {
  const i = connectionCategoryOrder.indexOf(id)
  return i < 0 ? connectionCategoryOrder.length - 1 : i
}

const words = computed(() => query.value.trim().toLowerCase().split(/\s+/).filter(Boolean))
const searching = computed(() => words.value.length > 0)

function matches(service: ConnectionService) {
  const haystack = [service.name, service.description, ...service.keywords, categoryName(service.category)].join(' ').toLowerCase()
  return words.value.every(w => haystack.includes(w))
}

const groups = computed(() => categories.value
  .filter(c => !category.value || c === category.value)
  .map(c => ({ id: c, label: category.value ? '' : categoryName(c), items: props.services.filter(s => s.category === c && matches(s)) }))
  .filter(g => g.items.length))

const elsewhere = computed(() => searching.value && category.value && !groups.value.length ? props.services.filter(matches).length : 0)
const currentName = computed(() => category.value ? categoryName(category.value) : '')

const rows = computed(() => groups.value.flatMap(g => g.items.map(entry => ({ key: entry.key, entry }))))
const list = usePickerList(rows, service => emit('pick', service))

const sidebar = computed(() => [
  { id: null as string | null, label: t('connections.picker.all'), count: props.services.length },
  ...categories.value.map(c => ({ id: c as string | null, label: categoryName(c), count: props.services.filter(s => s.category === c).length })),
])

function selectCategory(id: string | null) {
  category.value = id
  input.value?.inputRef?.focus()
}

onMounted(() => nextTick(() => input.value?.inputRef?.focus()))
</script>

<template>
  <div class="flex flex-col flex-1 min-h-0" data-testid="connection-service-picker">
    <div class="px-2 py-1.5 border-b border-default">
      <UInput
        ref="input"
        v-model="query"
        icon="i-lucide-search"
        variant="none"
        size="lg"
        class="w-full"
        role="combobox"
        aria-autocomplete="list"
        :aria-expanded="true"
        :aria-controls="list.listId"
        :aria-activedescendant="list.activeId.value"
        :aria-label="t('connections.picker.search')"
        :placeholder="category ? t('connections.picker.searchIn', { category: currentName }) : t('connections.picker.search')"
        data-testid="connection-service-search"
        @keydown="list.onKeydown"
      />
    </div>
    <div class="flex flex-1 min-h-0 max-sm:flex-col">
      <nav
        v-if="categories.length > 1"
        class="shrink-0 sm:w-[200px] sm:border-e border-default p-2 flex sm:flex-col gap-0.5 max-sm:overflow-x-auto max-sm:border-b"
        :aria-label="t('connections.picker.categories')"
      >
        <button
          v-for="c in sidebar"
          :key="c.id ?? 'all'"
          type="button"
          class="flex items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-sm text-start shrink-0 focus-visible:outline-2 focus-visible:outline-primary"
          :class="category === c.id ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:bg-elevated/60 hover:text-default'"
          :aria-pressed="category === c.id"
          @click="selectCategory(c.id)"
        >
          <span class="truncate">{{ c.label }}</span>
          <span class="text-xs text-dimmed tabular-nums max-sm:hidden">{{ c.count }}</span>
        </button>
      </nav>
      <div class="flex-1 min-h-0 min-w-0 overflow-y-auto p-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary" tabindex="0">
        <div :id="list.listId" role="listbox" :aria-label="t('connections.picker.results')">
          <div v-for="g in groups" :key="g.id" role="group" :aria-labelledby="g.label ? `${list.listId}-${g.id}` : undefined" :aria-label="g.label ? undefined : currentName" class="not-first:mt-3">
            <p v-if="g.label" :id="`${list.listId}-${g.id}`" class="px-3 pt-1 pb-1 text-xs font-medium text-muted">
              {{ g.label }}
            </p>
            <div
              v-for="service in g.items"
              :id="list.rowId(service.key)"
              :key="service.key"
              role="option"
              :aria-selected="list.activeId.value === list.rowId(service.key)"
              class="group flex items-center gap-3 rounded-md px-3 py-2.5 min-h-15 cursor-pointer select-none"
              :class="list.activeId.value === list.rowId(service.key) ? 'bg-elevated' : 'hover:bg-elevated/60'"
              :data-testid="`connection-service-${service.key}`"
              @click="list.choose(service)"
              @mousemove="list.activeId.value !== list.rowId(service.key) && (list.active.value = rows.findIndex(r => r.key === service.key))"
            >
              <ConnectionsServiceLogo :logo="service.logo" />
              <div class="min-w-0 flex-1">
                <div class="flex items-baseline gap-2 min-w-0">
                  <span class="text-sm font-medium text-highlighted truncate">{{ service.name }}</span>
                  <span v-if="searching && !category" class="text-xs text-dimmed truncate">{{ categoryName(service.category) }}</span>
                </div>
                <p class="text-[13px] leading-snug text-muted line-clamp-2">
                  {{ service.description }}
                </p>
              </div>
              <UIcon
                name="i-lucide-chevron-right"
                class="size-4 shrink-0 text-muted"
                :class="list.activeId.value === list.rowId(service.key) ? 'opacity-100' : 'opacity-0 group-hover:opacity-100'"
                aria-hidden="true"
              />
            </div>
          </div>
        </div>
        <div v-if="!rows.length" class="py-12 px-6 text-center">
          <UIcon name="i-lucide-search-x" class="size-6 text-dimmed mb-2" />
          <p class="text-sm text-highlighted">
            {{ category ? t('connections.picker.noneIn', { category: currentName, query: query.trim() }) : t('connections.picker.none', { query: query.trim() }) }}
          </p>
          <p class="text-sm text-muted mt-1">
            {{ elsewhere ? t('connections.picker.otherMatches', elsewhere) : t('connections.picker.noneHelp') }}
          </p>
          <UButton v-if="elsewhere" size="sm" color="neutral" variant="outline" class="mt-3" @click="selectCategory(null)">
            {{ t('connections.picker.searchAll') }}
          </UButton>
        </div>
      </div>
    </div>
  </div>
</template>
