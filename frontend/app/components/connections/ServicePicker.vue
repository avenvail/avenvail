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
				class="shrink-0 sm:w-64 sm:border-e border-default p-2 flex sm:flex-col gap-0.5 max-sm:overflow-x-auto max-sm:border-b"
				:aria-label="t('connections.picker.categories')"
			>
				<button
					v-for="c in sidebar"
					:key="c.id ?? 'all'"
					type="button"
					class="flex items-center gap-2 rounded-md px-2.5 py-1.5 text-sm text-start shrink-0 focus-visible:outline-2 focus-visible:outline-primary"
					:class="category === c.id ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:bg-elevated/60 hover:text-default'"
					:aria-pressed="category === c.id"
					:data-testid="`connection-category-${c.id ?? 'all'}`"
					@click="selectCategory(c.id)"
				>
					<span class="truncate">{{ c.label }}</span>
					<span class="ms-auto ps-1 text-xs tabular-nums" :class="category === c.id ? 'text-muted' : 'text-dimmed'">{{ c.count }}</span>
				</button>
			</nav>
			<div class="flex-1 min-h-0 min-w-0 overflow-y-auto p-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary" tabindex="0">
				<div :id="list.listId" role="listbox" :aria-label="t('connections.picker.results')">
					<div
						v-for="section in sections"
						:key="section.id"
						role="group"
						:aria-labelledby="sectionLabel(section) ? `${list.listId}-${section.id}` : undefined"
						:aria-label="sectionLabel(section) ? undefined : (currentName || t('connections.picker.results'))"
						class="not-first:mt-5"
						:data-testid="`connection-section-${section.id}`"
					>
						<div
							v-if="sectionLabel(section)"
							:id="`${list.listId}-${section.id}`"
							class="sticky -top-2 z-10 -mx-2 mb-1 flex items-baseline gap-2 bg-default px-5 pt-2 pb-2 border-b border-default"
						>
							<span class="text-sm font-semibold text-highlighted">{{ sectionLabel(section) }}</span>
							<span class="text-xs text-dimmed tabular-nums">{{ section.subsections.reduce((n, sub) => n + sub.items.length, 0) }}</span>
						</div>
						<div v-for="sub in section.subsections" :key="sub.id" class="not-first:mt-3">
							<p
								v-if="subsectionLabel(section, sub)"
								class="px-3 pt-1 pb-1 text-xs font-medium uppercase tracking-wide text-muted"
								:data-testid="`connection-subsection-${sub.id}`"
							>
								{{ subsectionLabel(section, sub) }}
							</p>
							<div
								v-for="service in sub.items"
								:id="list.rowId(service.key)"
								:key="service.key"
								role="option"
								:aria-selected="list.activeId.value === list.rowId(service.key)"
								class="group flex items-center gap-3 rounded-md px-3 h-14 cursor-pointer select-none scroll-mt-12"
								:class="list.activeId.value === list.rowId(service.key) ? 'bg-elevated' : 'hover:bg-elevated/60'"
								:data-testid="`connection-service-${service.key}`"
								@click="list.choose(service)"
								@mousemove="list.activeId.value !== list.rowId(service.key) && (list.active.value = rows.findIndex(r => r.key === service.key))"
							>
								<ConnectionsServiceLogo :logo="service.logo" plain />
								<div class="min-w-0 flex-1">
									<div class="flex items-baseline gap-2 min-w-0">
										<span class="text-sm font-medium text-highlighted truncate">{{ service.name }}</span>
										<span v-if="searching && !category" class="text-xs text-dimmed truncate">{{ categoryName(service.category) }}</span>
									</div>
									<p class="text-[13px] leading-snug text-muted truncate">
										{{ service.description }}
									</p>
								</div>
								<UIcon
									name="i-lucide-chevron-right"
									class="size-4 shrink-0 text-muted transition-opacity"
									:class="list.activeId.value === list.rowId(service.key) ? 'opacity-100' : 'opacity-0 group-hover:opacity-100'"
									aria-hidden="true"
									data-testid="connection-service-chevron"
								/>
							</div>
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

<script setup lang="ts">
const props = defineProps<{ services: ConnectionService[] }>()
const emit = defineEmits<{ pick: [service: ConnectionService] }>()

const { t } = useI18n()
const { categoryName, groupName } = useConnections()

const query = ref('')
const category = ref<string | null>(null)
const input = useTemplateRef<{ inputRef: HTMLInputElement | null }>('input')

const categories = computed(() => sortCategories(props.services.map(s => s.category)))
const searching = computed(() => searchWords(query.value).length > 0)

const sections = computed(() => connectionCatalog(props.services, { category: category.value, query: query.value, categoryName, groupName }))
const counts = computed(() => connectionCategoryCounts(props.services, query.value, categoryName, groupName))

const elsewhere = computed(() => searching.value && category.value && !sections.value.length ? counts.value.get(null) ?? 0 : 0)
const currentName = computed(() => category.value ? categoryName(category.value) : '')

const rows = computed(() => sections.value.flatMap(section => section.subsections.flatMap(sub => sub.items.map(entry => ({ key: entry.key, entry })))))
const list = usePickerList(rows, service => emit('pick', service))

const sidebar = computed(() => [
	{ id: null as string | null, label: t('connections.picker.all'), count: counts.value.get(null) ?? 0 },
	...categories.value.map(c => ({ id: c as string | null, label: categoryName(c), count: counts.value.get(c) ?? 0 })),
])

function sectionLabel(section: CatalogSection<ConnectionService>) {
	return !category.value && !searching.value && section.category ? categoryName(section.category) : ''
}

function subsectionLabel(section: CatalogSection<ConnectionService>, sub: CatalogSubsection<ConnectionService>) {
	if (searching.value || !sub.group || !section.category) return ''
	if (!category.value) return groupName(section.category, sub.group)
	return section.subsections.length > 1 ? groupName(section.category, sub.group) : ''
}

function selectCategory(id: string | null) {
	category.value = id
	input.value?.inputRef?.focus()
}

onMounted(() => nextTick(() => input.value?.inputRef?.focus()))
</script>
