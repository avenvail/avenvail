<template>
	<UDashboardPanel id="workflow-templates">
		<template #header>
			<UDashboardNavbar :title="t('automations.templates.title')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #right>
					<input ref="fileInput" type="file" accept=".json,application/json" class="hidden" data-testid="template-file" @change="importFile">
					<UButton icon="i-lucide-file-up" color="neutral" variant="outline" :aria-label="t('automations.templates.import')" data-testid="workflow-import" @click="fileInput?.click()">
						<span class="hidden sm:inline">{{ t('automations.templates.import') }}</span>
					</UButton>
					<UButton icon="i-lucide-plus" to="/automations?new=1" data-testid="template-scratch">
						{{ t('automations.templates.createFromScratch') }}
					</UButton>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<div class="space-y-1">
				<UBreadcrumb :items="[{ label: t('nav.workflows'), to: '/automations' }, { label: t('automations.templates.title') }]" />
				<p class="text-muted text-sm">
					{{ t('automations.templates.subtitle') }}
					<AppDocsLink path="/automations/templates" class="align-baseline" />
				</p>
			</div>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('automations.templates.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="retry">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<div v-else class="flex flex-col lg:flex-row gap-6">
				<nav class="lg:w-56 shrink-0" :aria-label="t('automations.templates.categoriesLabel')">
					<USelect
						v-model="categoryValue"
						:items="categoryItems"
						class="w-full lg:hidden"
						:aria-label="t('automations.templates.categoriesLabel')"
						data-testid="template-category-select"
					/>
					<ul class="hidden lg:block space-y-0.5" data-testid="template-categories">
						<li v-for="item in categoryItems" :key="item.value">
							<button
								type="button"
								class="w-full flex items-center gap-2 rounded-md px-2.5 py-1.5 text-sm text-start transition-colors"
								:class="categoryValue === item.value ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:bg-elevated/50 hover:text-default'"
								:aria-current="categoryValue === item.value ? 'true' : undefined"
								:data-testid="`template-category-${item.value}`"
								@click="categoryValue = item.value"
							>
								<UIcon :name="item.icon" class="size-4 shrink-0" />
								<span class="flex-1 truncate">{{ item.label }}</span>
								<span class="text-meta tabular-nums">{{ item.count }}</span>
							</button>
						</li>
					</ul>
				</nav>

				<div class="flex-1 min-w-0 space-y-4">
					<div class="flex flex-wrap items-center gap-2">
						<UInput
							v-model="query"
							icon="i-lucide-search"
							:placeholder="t('automations.templates.search')"
							:aria-label="t('automations.templates.search')"
							size="sm"
							class="w-full sm:w-72"
							data-testid="template-search"
						/>
						<USelectMenu
							v-model="capabilities"
							:items="capabilityItems"
							value-key="value"
							multiple
							:search-input="false"
							size="sm"
							class="w-44"
							icon="i-lucide-blocks"
							:placeholder="t('automations.templates.capabilityFilter')"
							:aria-label="t('automations.templates.capabilityFilter')"
							data-testid="template-capability-filter"
						/>
						<USelect
							v-model="statusValue"
							:items="statusItems"
							size="sm"
							class="w-44"
							:aria-label="t('automations.templates.statusFilter.label')"
							data-testid="template-status-filter"
						/>
					</div>

					<UEmpty
						v-if="shown.length === 0 && loaded"
						icon="i-lucide-search-x"
						:title="t('automations.templates.noMatches')"
						:actions="[{ label: t('automations.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]"
						class="py-16"
						data-testid="template-no-matches"
					/>
					<div v-else class="grid gap-3 sm:grid-cols-2 xl:grid-cols-3" data-testid="template-grid">
						<AutomationsTemplateCard v-for="item in shown" :key="item.slug ?? item.id ?? item.name" :template="item" :status="statusOf(item)" />
					</div>
				</div>
			</div>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
const { t, te } = useI18n()
const route = useRoute()
const router = useRouter()
const connections = useConnections()
const { templates, loaded, ensure, refresh, statusOf } = useWorkflowTemplates()
const { importFile } = useTemplateImport()
const fileInput = ref<HTMLInputElement | null>(null)

useHead({ title: () => t('automations.templates.title') })

const error = ref<unknown>(null)

async function retry() {
	try {
		await Promise.all([refresh(), connections.ensure()])
		error.value = null
	}
	catch (e) {
		error.value = e
	}
}

try {
	await Promise.all([ensure(), connections.ensure()])
}
catch (e) {
	error.value = e
}

const statuses: TemplateStatus[] = ['ready', 'setup', 'unavailable']

function queryValue(name: string) {
	return typeof route.query[name] === 'string' ? route.query[name] as string : ''
}

function setQuery(name: string, value: string | undefined) {
	router.replace({ query: { ...route.query, [name]: value || undefined } })
}

const query = computed({
	get: () => queryValue('q'),
	set: (value: string) => setQuery('q', value),
})
const categoryValue = computed({
	get: () => templateCategories.some(c => c.id === queryValue('category')) ? queryValue('category') : 'all',
	set: (value: string) => setQuery('category', value === 'all' ? undefined : value),
})
const capabilities = computed<string[]>({
	get: () => queryValue('needs').split(',').filter(Boolean),
	set: value => setQuery('needs', value.join(',')),
})
const statusValue = computed({
	get: () => statuses.includes(queryValue('status') as TemplateStatus) ? queryValue('status') : 'any',
	set: (value: string) => setQuery('status', value === 'any' ? undefined : value),
})

const counts = computed(() => categoryCounts(templates.value))
const categoryItems = computed(() => [
	{ value: 'all', label: t('automations.templates.allCategories'), icon: 'i-lucide-layout-grid', count: templates.value.length },
	...templateCategories.filter(c => counts.value.has(c.id)).map(c => ({ value: c.id, label: t(`automations.templates.categories.${c.id}`), icon: c.icon, count: counts.value.get(c.id) ?? 0 })),
])

const capabilityItems = computed(() => [...new Set(templates.value.flatMap(i => i.capabilities))].map(value => ({
	value,
	label: te(`automations.templates.capabilities.${value}`) ? t(`automations.templates.capabilities.${value}`) : value,
	icon: capabilityIcon(value),
})))

const statusItems = computed(() => [
	{ value: 'any', label: t('automations.templates.statusFilter.any') },
	...statuses.map(value => ({ value, label: t(`automations.templates.status.${value}`) })),
])

const shown = computed(() => filterTemplates(templates.value, {
	query: query.value,
	category: categoryValue.value === 'all' ? null : categoryValue.value as TemplateCategory,
	capabilities: capabilities.value,
	status: statusValue.value === 'any' ? null : statusValue.value as TemplateStatus,
}, statusOf))

function clearFilters() {
	router.replace({ query: {} })
}
</script>
