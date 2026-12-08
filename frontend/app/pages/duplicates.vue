<template>
	<UDashboardPanel id="duplicates">
		<template #header>
			<UDashboardNavbar :title="t('nav.duplicates')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<div class="flex flex-col gap-1">
				<div class="flex flex-wrap items-center gap-x-6 gap-y-3 min-h-9">
					<p v-if="totals.groups > 0" class="me-auto font-medium text-highlighted tabular-nums" data-testid="duplicates-summary">
						{{ summary }}
					</p>
					<div v-if="totals.groups > 0" class="flex items-center gap-2">
						<USelect v-model="sort" :items="sortOptions" :aria-label="t('duplicates.sortLabel')" class="w-48" :ui="{ base: 'ring-default' }" data-testid="duplicates-sort" />
						<div class="flex rounded-md border border-default p-0.5 gap-0.5" role="group" :aria-label="t('files.viewLabel')">
							<AppIconButton
								icon="i-lucide-layout-grid" size="sm" :variant="view === 'grid' ? 'soft' : 'ghost'"
								:label="t('files.gridView')" :aria-pressed="view === 'grid'" @click="view = 'grid'"
							/>
							<AppIconButton
								icon="i-lucide-list" size="sm" :variant="view === 'list' ? 'soft' : 'ghost'"
								:label="t('files.listView')" :aria-pressed="view === 'list'" data-testid="duplicates-list-view" @click="view = 'list'"
							/>
						</div>
					</div>
				</div>
				<p class="text-sm text-muted">
					{{ t('duplicates.intro') }}
				</p>
			</div>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('duplicates.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="load">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<ul v-else-if="loading && items.length === 0" :class="gridClass" :aria-label="t('duplicates.loading')" aria-busy="true" data-testid="duplicates-loading">
				<li v-for="n in 8" :key="n" class="p-2">
					<div class="pe-2 pb-2">
						<USkeleton class="aspect-[4/3] rounded-lg" />
					</div>
					<USkeleton class="h-4 w-3/4 mt-2.5" />
					<USkeleton class="h-3 w-1/2 mt-2" />
				</li>
			</ul>

			<UEmpty
				v-else-if="items.length === 0"
				icon="i-lucide-copy-check"
				:title="t('duplicates.empty')"
				:description="t('duplicates.emptyHelp')"
				:actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
				class="py-16"
			/>

			<ul v-else-if="view === 'grid'" :class="gridClass" data-testid="duplicate-groups">
				<li v-for="group in items" :key="group.sha256">
					<DuplicatesCard :group="group" @open="open(group)" />
				</li>
			</ul>

			<DuplicatesTable v-else :groups="items" @open="open" />

			<div v-if="nextCursor && !error" class="flex justify-center">
				<UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
					{{ t('files.loadMore') }}
				</UButton>
			</div>

			<USlideover
				v-model:open="panelOpen"
				:title="selected?.preview.name"
				:description="t('duplicates.panelDescription')"
				:ui="{ content: 'max-w-lg', title: 'truncate' }"
			>
				<template #body>
					<DuplicatesGroupPanel v-if="selected" v-model:keep="keepId" :group="selected" :busy="!!busy || !reviewed" @trash="confirmTrash(selected, $event)" />
				</template>
				<template #footer>
					<div v-if="selected" class="flex w-full justify-end">
						<UButton
							icon="i-lucide-trash-2" color="neutral"
							:loading="!!busy || !reviewed"
							:disabled="!keepId || !reviewed || selected.files.length < selected.count"
							data-testid="keep-selected"
							@click="confirmKeep(selected)"
						>
							{{ t('duplicates.keepSelected', selected.files.length - 1) }}
						</UButton>
					</div>
				</template>
			</USlideover>

			<AppConfirmDialog
				v-model:open="confirmOpen"
				:title="confirmTitle"
				:confirm-label="retentionDays ? t('fileDetail.moveToTrash') : t('common.delete')"
				:busy="!!busy"
				confirm-testid="confirm-trash-copies"
				@confirm="run"
			>
				<div v-if="pending" class="space-y-3 text-sm">
					<i18n-t v-if="pending.keep" :keypath="retentionDays ? 'duplicates.keepBody' : 'duplicates.keepBodyDelete'" tag="p">
						<template #name>
							<strong class="break-all">{{ pending.keep.name }}</strong>
						</template>
					</i18n-t>
					<i18n-t v-else :keypath="retentionDays ? 'duplicates.trashFileBody' : 'duplicates.deleteFileBody'" tag="p">
						<template #name>
							<strong class="break-all">{{ pending.copies[0]!.name }}</strong>
						</template>
					</i18n-t>
					<UAlert
						v-if="warnings.shared" color="warning" variant="subtle" icon="i-lucide-link-2-off"
						:title="pending.copies.length === 1 ? t('duplicates.warnSharedOne') : t('duplicates.warnShared', { n: warnings.shared }, warnings.shared)"
						:description="t(retentionDays ? 'duplicates.warnSharedHelp' : 'duplicates.warnSharedHelpDelete')"
						data-testid="warn-shared"
					/>
					<UAlert
						v-if="warnings.metadata" color="neutral" variant="subtle" icon="i-lucide-tags"
						:title="pending.copies.length === 1 ? t('duplicates.warnMetadataOne') : t('duplicates.warnMetadata', { n: warnings.metadata }, warnings.metadata)"
						:description="t(retentionDays ? 'duplicates.warnMetadataHelp' : 'duplicates.warnMetadataHelpDelete')"
						data-testid="warn-metadata"
					/>
					<p class="text-muted" data-testid="confirm-recovery">
						{{ retentionDays ? t('duplicates.trashedHelp') : t('duplicates.noTrash') }}
					</p>
				</div>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()

const { items, nextCursor, loading, loadingMore, error, load, reload, loadMore, totals, sort, view, busy, readGroup, cleanUp } = useDuplicates()
const { ensure } = useFolders()
ensure().catch(() => {})
load()

const gridClass = '-mx-2 grid gap-x-2 gap-y-4 lg:gap-x-4 lg:gap-y-6 grid-cols-1 min-[440px]:grid-cols-2 md:grid-cols-[repeat(auto-fill,minmax(220px,1fr))]'

const sortOptions = computed(() => duplicateSorts.map(value => ({ value, label: t(`duplicates.sort.${value}`) })))

const summary = computed(() => [
	t('duplicates.stat.groups', { n: totals.value.groups.toLocaleString() }, totals.value.groups),
	t('duplicates.stat.extra', { n: totals.value.extra.toLocaleString() }, totals.value.extra),
	t('duplicates.recoverable', { size: formatBytes(totals.value.wasted) }),
].join(' · '))

const selected = ref<Api.DuplicateGroup | null>(null)
const keepId = ref<string | null>(null)
const panelOpen = computed({
	get: () => !!selected.value,
	set: (v) => { if (!v) selected.value = null },
})

const { data: instance } = useAsyncData('instance', () => Api.getInstance().then(r => r.data))
const retentionDays = computed(() => instance.value?.trashRetentionDays ?? 0)

const notifyError = useErrorToast()
const reviewed = ref(false)

/** Shows the listed copies at once, and allows cleanup only once every copy has been read fresh. */
async function open(group: Api.DuplicateGroup) {
	keepId.value = group.files[0]?.id ?? null
	selected.value = group
	reviewed.value = false
	try {
		const full = await readGroup(group.sha256)
		if (selected.value?.sha256 !== group.sha256) return
		selected.value = full
		reviewed.value = !!full
		if (!full) reload()
	}
	catch (e) {
		notifyError(t('duplicates.loadError'), e)
	}
}

const pending = ref<{ group: Api.DuplicateGroup, copies: Api.DuplicateCopy[], keep?: Api.DuplicateCopy } | null>(null)
const confirmOpen = computed({
	get: () => !!pending.value,
	set: (v) => { if (!v) pending.value = null },
})
const warnings = computed(() => trashWarnings(pending.value?.copies ?? []))
const confirmTitle = computed(() => {
	const p = pending.value
	if (!p) return ''
	if (!p.keep) return t(retentionDays.value ? 'duplicates.trashFileTitle' : 'duplicates.deleteFileTitle')
	return t(retentionDays.value ? 'duplicates.keepTitle' : 'duplicates.keepTitleDelete', p.copies.length)
})

function confirmTrash(group: Api.DuplicateGroup, copies: Api.DuplicateCopy[]) {
	pending.value = { group, copies }
}

function confirmKeep(group: Api.DuplicateGroup) {
	const keep = group.files.find(f => f.id === keepId.value)
	if (!keep) return
	pending.value = { group, copies: group.files.filter(f => f.id !== keep.id), keep }
}

async function run() {
	const p = pending.value
	if (!p) return
	const after = await cleanUp(p.group, p.copies.map(c => c.id), p.keep?.id)
	pending.value = null
	if (selected.value?.sha256 === p.group.sha256) selected.value = after
}
</script>
