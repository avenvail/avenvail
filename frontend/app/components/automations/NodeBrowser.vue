<template>
	<UModal
		v-model:open="open"
		:title="t(trigger ? 'automations.picker.triggerTitle' : 'automations.picker.title')"
		:content="{ onOpenAutoFocus: focusSearch, onCloseAutoFocus: closeFocus }"
		:ui="{
			content: 'w-[95vw] max-w-[840px] h-[min(620px,85dvh)] max-h-[85dvh] divide-y-0',
			header: 'border-b border-default min-h-0 py-3 sm:px-4',
			body: 'p-0 sm:p-0 flex flex-col min-h-0 overflow-hidden',
			footer: 'border-t border-default py-2 sm:px-4 max-sm:hidden',
			close: 'top-2.5 end-2.5',
		}"
	>
		<template #body>
			<div class="flex flex-col flex-1 min-h-0" data-testid="node-picker" data-mode="browse">
				<div class="border-b border-default">
					<div class="flex items-center gap-x-2 px-2 py-1.5 max-sm:flex-wrap">
						<UInput
							ref="input"
							v-model="query"
							icon="i-lucide-search"
							variant="none"
							size="lg"
							class="flex-1 min-w-0 max-sm:basis-full"
							role="combobox"
							aria-autocomplete="list"
							:aria-expanded="true"
							:aria-controls="list.listId"
							:aria-activedescendant="list.activeId.value"
							:aria-label="t(trigger ? 'automations.picker.searchTriggers' : 'automations.picker.search')"
							:placeholder="category ? t('automations.picker.searchIn', { category: categoryName }) : t(trigger ? 'automations.picker.searchTriggers' : 'automations.picker.search')"
							data-testid="node-search"
							@keydown="list.onKeydown"
						/>
						<div v-if="filterable" class="flex items-center gap-1 shrink-0 max-sm:w-full max-sm:justify-between max-sm:ps-2.5">
							<UTooltip :text="t('automations.picker.filters.readyHint')" :content="{ side: 'bottom' }">
								<UCheckbox
									v-model="pickerFilters.ready.value"
									:label="t('automations.picker.filters.ready')"
									class="px-1.5"
									:ui="{ root: 'items-center', label: 'font-normal text-default whitespace-nowrap' }"
									data-testid="node-ready"
								/>
							</UTooltip>
							<AutomationsNodePickerFilters
								:availability="filters.availability"
								:integrations="filters.integrations"
								:options="integrationOptions"
								:count="pickerFilters.count.value"
								:active="pickerFilters.active.value"
								@update:availability="pickerFilters.setAvailability"
								@update:integrations="pickerFilters.setIntegrations"
								@reset="clearFilters"
							/>
						</div>
					</div>
					<div v-if="chips.length" class="flex flex-wrap items-center gap-1.5 px-3 pb-2" data-testid="node-filter-chips">
						<UBadge
							v-for="chip in chips"
							:key="chip.id"
							color="neutral"
							variant="subtle"
							size="sm"
							class="gap-0.5 pe-0.5 text-xs"
							:data-testid="`node-chip-${chip.id}`"
						>
							{{ chip.label }}
							<AppIconButton
								icon="i-lucide-x"
								size="xs"
								class="p-0.5"
								:label="t('automations.picker.filters.remove', { name: chip.label })"
								tooltip-disabled
								@click="chip.remove()"
							/>
						</UBadge>
						<UButton size="xs" color="neutral" variant="link" class="ms-auto px-0" data-testid="node-filters-clear" @click="clearFilters">
							{{ t('automations.picker.filters.clearAll') }}
						</UButton>
					</div>
				</div>
				<div class="flex flex-1 min-h-0 max-sm:flex-col">
					<nav
						v-if="categories.length > 1"
						class="shrink-0 sm:w-[204px] sm:border-e border-default p-2 flex sm:flex-col gap-0.5 max-sm:overflow-x-auto sm:overflow-y-auto max-sm:border-b"
						:aria-label="t('automations.picker.categories')"
						data-testid="node-categories"
					>
						<template v-for="(c, i) in sidebar" :key="c.id ?? 'all'">
							<button
								type="button"
								class="flex items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-sm text-start shrink-0 focus-visible:outline-2 focus-visible:outline-primary"
								:class="category === c.id ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:bg-elevated/60 hover:text-default'"
								:aria-pressed="category === c.id"
								@click="selectCategory(c.id)"
							>
								<span class="flex items-center gap-2 min-w-0">
									<UIcon :name="c.icon" class="size-4 shrink-0" :class="category === c.id ? 'text-default' : 'text-dimmed'" aria-hidden="true" />
									<span class="truncate">{{ c.label }}</span>
								</span>
								<span class="text-xs tabular-nums max-sm:hidden" :class="c.count ? 'text-dimmed' : 'text-dimmed/60'">{{ c.count }}</span>
							</button>
							<template v-if="i === 0">
								<USeparator class="my-1 px-1 max-sm:hidden" data-testid="node-categories-divider" />
								<USeparator orientation="vertical" class="mx-1 h-5 self-center sm:hidden" />
							</template>
						</template>
					</nav>
					<div class="flex-1 min-h-0 min-w-0 overflow-y-auto p-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary" tabindex="0" data-testid="node-results">
						<p v-if="searching && category && results.length" class="flex items-center gap-1 px-3 pt-1 pb-2 text-xs text-muted">
							{{ t('automations.picker.scoped', { category: categoryName }) }}
							<UButton size="xs" color="neutral" variant="link" class="p-0" @click="selectCategory(null)">
								{{ t('automations.picker.searchAll') }}
							</UButton>
						</p>
						<div :id="list.listId" role="listbox" :aria-label="t('automations.picker.results')">
							<div v-for="g in groups" :key="g.id" role="group" :aria-labelledby="g.label ? `${list.listId}-${g.id}` : undefined" :aria-label="g.label ? undefined : categoryName || t('automations.picker.results')" class="not-first:mt-3">
								<p v-if="g.label && g.entries.length" :id="`${list.listId}-${g.id}`" class="px-3 pt-1 pb-1 text-xs font-medium text-muted">
									{{ g.label }}
								</p>
								<AutomationsNodeRow
									v-for="entry in g.entries"
									:key="`${g.id}:${entry.node.type}`"
									:entry="entry"
									:row-id="list.rowId(`${g.id}:${entry.node.type}`)"
									:active="list.activeId.value === list.rowId(`${g.id}:${entry.node.type}`)"
									:show-category="searching && !category"
									@pick="list.choose(entry)"
									@hover="list.active.value = rows.findIndex(r => r.key === `${g.id}:${entry.node.type}`)"
								/>
							</div>
						</div>
						<p v-if="!rows.length && waiting" class="py-12 px-6 text-center text-sm text-muted" data-testid="node-loading">
							{{ t('automations.picker.loading') }}
						</p>
						<div v-else-if="!rows.length && empty === 'not-ready'" class="py-12 px-6 text-center" data-testid="node-empty" data-reason="not-ready">
							<UIcon name="i-lucide-plug" class="size-6 text-dimmed mb-2" />
							<p class="text-sm text-highlighted">
								{{ t('automations.picker.filters.noneReady') }}
							</p>
							<p class="text-sm text-muted mt-1">
								{{ t('automations.picker.filters.noneReadyHelp') }}
							</p>
							<UButton size="sm" color="neutral" variant="outline" class="mt-3" data-testid="node-show-all" @click="pickerFilters.setAvailability('all')">
								{{ t('automations.picker.filters.showAll') }}
							</UButton>
						</div>
						<div v-else-if="!rows.length && empty === 'filtered'" class="py-12 px-6 text-center" data-testid="node-empty" data-reason="filtered">
							<UIcon name="i-lucide-filter" class="size-6 text-dimmed mb-2" />
							<p class="text-sm text-highlighted">
								{{ t('automations.picker.filters.none') }}
							</p>
							<p class="text-sm text-muted mt-1">
								{{ elsewhere ? t('automations.picker.otherMatches', elsewhere) : t('automations.picker.filters.noneHelp') }}
							</p>
							<div class="mt-3 flex justify-center gap-2">
								<UButton v-if="elsewhere" size="sm" color="neutral" variant="outline" data-testid="node-search-all" @click="selectCategory(null)">
									{{ t('automations.picker.searchAll') }}
								</UButton>
								<UButton size="sm" color="neutral" variant="outline" data-testid="node-clear-filters" @click="clearFilters">
									{{ t('automations.picker.filters.clear') }}
								</UButton>
							</div>
						</div>
						<div v-else-if="!rows.length" class="py-12 px-6 text-center" data-testid="node-empty">
							<UIcon name="i-lucide-search-x" class="size-6 text-dimmed mb-2" />
							<template v-if="searching">
								<p class="text-sm text-highlighted">
									{{ category ? t('automations.picker.noneIn', { category: categoryName, query: query.trim() }) : t('automations.picker.none', { query: query.trim() }) }}
								</p>
								<p class="text-sm text-muted mt-1">
									{{ elsewhere ? t('automations.picker.otherMatches', elsewhere) : t('automations.picker.noneHelp') }}
								</p>
								<UButton v-if="elsewhere" size="sm" color="neutral" variant="outline" class="mt-3" data-testid="node-search-all" @click="selectCategory(null)">
									{{ t('automations.picker.searchAll') }}
								</UButton>
							</template>
							<p v-else class="text-sm text-muted">
								{{ t('automations.picker.empty') }}
							</p>
						</div>
					</div>
				</div>
			</div>
		</template>
		<template #footer>
			<div class="flex items-center gap-4 text-xs text-muted w-full">
				<span class="flex items-center gap-1"><UKbd value="arrowup" /><UKbd value="arrowdown" />{{ t('automations.picker.move') }}</span>
				<span class="flex items-center gap-1"><UKbd value="enter" />{{ t('automations.picker.add') }}</span>
				<span class="flex items-center gap-1"><UKbd value="escape" />{{ t('automations.picker.close') }}</span>
				<span class="ms-auto tabular-nums" data-testid="node-count">{{ countText }}</span>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
const props = defineProps<{ context: PickerContext, initialQuery?: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const { t } = useI18n()
const trigger = computed(() => props.context.kind === 'trigger')
const filterable = computed(() => !trigger.value)
const pickerFilters = useNodePickerFilters()
const filters = computed(() => filterable.value ? pickerFilters.filters.value : noFilters)
const picker = useNodePicker(() => props.context, filters)
const query = ref('')
const category = ref<string | null>(null)
const input = useTemplateRef<{ inputRef: HTMLInputElement | null }>('input')

interface Group { id: string, label: string, entries: PickerEntry[] }

const searching = computed(() => query.value.trim().length > 0)
const filtering = computed(() => anyFilters(filters.value))
const results = computed(() => searching.value ? picker.search(query.value, category.value) : [])
const elsewhere = computed(() => searching.value && category.value && !results.value.length ? picker.search(query.value).length : 0)
const categoryName = computed(() => category.value ? picker.categoryLabel(category.value) : '')
const categories = computed(() => picker.categoriesFor(query.value))

const groups = computed<Group[]>(() => {
	if (searching.value) return [{ id: 'results', label: '', entries: results.value }]
	if (category.value) return [{ id: category.value, label: '', entries: picker.byCategory(category.value) }]
	const all: Group[] = []
	const { suggested, recent } = picker.featured(4)
	if (suggested.length) all.push({ id: 'suggested', label: t('automations.picker.suggested'), entries: suggested })
	if (recent.length) all.push({ id: 'recent', label: t('automations.picker.recent'), entries: recent })
	for (const c of categories.value) {
		const entries = picker.byCategory(c.id)
		if (entries.length) all.push({ id: c.id, label: c.label, entries })
	}
	return all
})

const rows = computed<PickerRow[]>(() => groups.value.flatMap(g => g.entries.map(entry => ({ key: `${g.id}:${entry.node.type}`, entry }))))
const list = usePickerList(rows, (entry) => {
	emit('pick', entry.node)
	open.value = false
})

/** Holds back an empty state that only says the connections haven't loaded yet. */
const waiting = computed(() => filtering.value && picker.pending.value)

/** Why nothing shows: `not-ready` when Ready to use alone hides steps that only need a connection set up. */
const empty = computed<'not-ready' | 'filtered' | null>(() => {
	if (!filtering.value) return null
	const f = filters.value
	if (f.availability === 'ready' && !f.integrations.length && !searching.value) {
		const here = category.value ? picker.entries.value.filter(e => e.category === category.value) : picker.entries.value
		if (here.some(e => needsSetup(e))) return 'not-ready'
	}
	return 'filtered'
})

const unique = (entries: PickerEntry[]) => new Set(entries.map(e => e.node.id)).size

const countText = computed(() => {
	const prefix = trigger.value ? 'automations.picker.countTriggers' : 'automations.picker.count'
	const total = category.value ? picker.entries.value.filter(e => e.category === category.value).length : picker.entries.value.length
	if (!filtering.value && !searching.value) return t(prefix, total)
	const shown = searching.value ? results.value : category.value ? picker.byCategory(category.value) : picker.visible.value
	return t(`${prefix}Of`, { shown: unique(shown), total }, total)
})

const integrationOptions = computed(() => filterable.value ? picker.integrations(category.value, query.value) : [])

const chips = computed(() => {
	const f = filters.value
	return [
		...f.integrations.map(key => ({ id: key, label: picker.integrationName(key), remove: () => pickerFilters.removeIntegration(key) })),
		...f.availability === 'setup' ? [{ id: 'setup', label: t('automations.picker.filters.setup'), remove: pickerFilters.clearSetup }] : [],
	]
})

watch(open, (value) => {
	if (!value) return
	query.value = props.initialQuery ?? ''
	category.value = null
	pickerFilters.restore()
	list.reset()
	picker.prepare()
}, { immediate: true })

const sidebar = computed(() => [
	{ id: null, label: t(trigger.value ? 'automations.picker.allTriggers' : 'automations.picker.all'), count: categories.value.reduce((n, c) => n + c.count, 0), icon: 'i-lucide-layout-grid' },
	...categories.value,
])

function selectCategory(id: string | null) {
	if (id !== category.value) pickerFilters.setIntegrations([])
	category.value = id
	input.value?.inputRef?.focus()
}

function clearFilters() {
	pickerFilters.clear()
	input.value?.inputRef?.focus()
}

function focusSearch(e: Event) {
	e.preventDefault()
	input.value?.inputRef?.focus()
}

function closeFocus(e: Event) {
	if (list.wasChosen()) e.preventDefault()
}
</script>
