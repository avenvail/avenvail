<template>
	<UDashboardPanel id="shares" :ui="{ body: 'sm:overflow-y-hidden' }">
		<template #header>
			<UDashboardNavbar :title="t('nav.shares')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>
			<UDashboardToolbar>
				<UTabs v-model="state" :items="stateItems" :content="false" variant="link" size="sm" class="-mb-px" :aria-label="t('shares.filterLabel')" />
			</UDashboardToolbar>
		</template>

		<template #body>
			<div class="flex flex-col gap-3 w-full sm:flex-1 sm:min-h-0">
				<div class="flex flex-col sm:flex-row sm:items-start gap-2 shrink-0" data-testid="shares-toolbar">
					<div class="flex flex-1 min-w-0 flex-wrap items-center gap-2">
						<UInput
							v-model="search"
							icon="i-lucide-search"
							:placeholder="t('shares.search')"
							:aria-label="t('shares.searchLabel')"
							class="w-full sm:w-64"
							data-testid="shares-search"
						>
							<template v-if="search" #trailing>
								<AppIconButton icon="i-lucide-x" size="xs" variant="link" :label="t('shares.clearSearch')" @click="search = ''" />
							</template>
						</UInput>
						<UButton
							v-if="file"
							icon="i-lucide-file"
							trailing-icon="i-lucide-x"
							color="neutral"
							variant="soft"
							class="max-w-56"
							:aria-label="t('shares.clearFile', { name: fileName ?? '' })"
							data-testid="shares-file-filter"
							@click="file = undefined"
						>
							<span class="truncate">{{ fileName ?? t('shares.oneFile') }}</span>
						</UButton>
						<USelect v-model="accessModel" :items="accessItems" :aria-label="t('shares.access.label')" class="min-w-36" />
						<USelect v-model="expiryModel" :items="expiryItems" :aria-label="t('shares.expiry.label')" class="min-w-36" />
						<UButton v-if="filtered" icon="i-lucide-x" color="neutral" variant="ghost" @click="clearFilters">
							{{ t('shares.clearFilters') }}
						</UButton>
					</div>
					<USelect v-model="sort" :items="sortItems" icon="i-lucide-arrow-up-down" :aria-label="t('shares.sort.label')" class="sm:shrink-0 sm:min-w-40" />
				</div>

				<div v-if="selection.size.value" class="flex shrink-0 items-center gap-2 h-10 px-3 rounded-md bg-elevated text-sm" data-testid="shares-selection">
					<span class="font-medium tabular-nums">{{ t('shares.selected', { n: selection.size.value }, selection.size.value) }}</span>
					<UButton icon="i-lucide-ban" size="sm" color="error" variant="soft" @click="bulkOpen = true">
						{{ t('shares.revokeSelected') }}
					</UButton>
					<UButton size="sm" color="neutral" variant="ghost" class="ms-auto" @click="selection.clear()">
						{{ t('shares.clearSelection') }}
					</UButton>
				</div>

				<UAlert v-if="error" color="error" variant="subtle" :title="t('shares.loadError')" :description="problemMessage(error)">
					<template #actions>
						<UButton size="xs" color="neutral" variant="outline" @click="load">
							{{ t('common.retry') }}
						</UButton>
					</template>
				</UAlert>

				<UEmpty
					v-else-if="links.length === 0 && !loading && filtered"
					icon="i-lucide-search-x"
					:title="t('shares.noMatches')"
					:description="t('shares.noMatchesHelp')"
					:actions="[{ label: t('shares.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]"
					class="py-16"
				/>

				<UEmpty
					v-else-if="links.length === 0 && !loading"
					icon="i-lucide-link"
					:title="t(state === 'active' ? 'shares.emptyActive' : 'shares.empty')"
					:description="t('shares.emptyHelp')"
					:actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
					class="py-16"
				/>

				<div v-else-if="links.length" class="border border-default rounded-lg overflow-auto sm:min-h-0" data-testid="shared-links-scroll">
					<table class="w-full" data-testid="shared-links">
						<thead class="sticky top-0 z-10 text-muted text-meta bg-muted shadow-[inset_0_-1px_0_var(--ui-border)]">
							<tr>
								<th class="w-10 ps-3 py-2">
									<UCheckbox
										:model-value="allState"
										:disabled="!selectable.length"
										:aria-label="t('shares.selectAll')"
										@update:model-value="toggleAll"
									/>
								</th>
								<th class="text-start font-medium px-3 py-2">
									{{ t('shares.column.file') }}
								</th>
								<th class="text-start font-medium px-4 py-2 w-52 hidden sm:table-cell">
									{{ t('shares.column.access') }}
								</th>
								<th class="text-start font-medium px-4 py-2 w-44 hidden sm:table-cell">
									{{ t('shares.column.expires') }}
								</th>
								<th class="text-end font-medium px-4 py-2 w-24 hidden md:table-cell">
									{{ t('shares.column.views') }}
								</th>
								<th class="text-end font-medium px-4 py-2 w-32 hidden md:table-cell">
									{{ t('shares.column.downloads') }}
								</th>
								<th class="w-24 px-3 py-2">
									<span class="sr-only">{{ t('shares.column.actions') }}</span>
								</th>
							</tr>
						</thead>
						<tbody class="divide-y divide-default">
							<tr
								v-for="s in links"
								:key="s.id"
								class="h-14"
								:class="{ 'bg-elevated/50': selection.has(s.id) }"
								:data-state="shareState(s)"
							>
								<td class="ps-3 py-2">
									<UCheckbox
										v-if="!s.revokedAt"
										:model-value="selection.has(s.id)"
										:aria-label="t('shares.selectLink', { name: linkTitle(s) })"
										@update:model-value="selection.toggle(s.id)"
									/>
								</td>
								<td class="px-3 py-2 max-w-0 w-full">
									<component :is="libraryLink(s) ? NuxtLink : 'div'" :to="libraryLink(s)" class="flex items-center gap-3 min-w-0 rounded-sm group">
										<span class="relative size-9 shrink-0 rounded-md border border-default overflow-hidden">
											<FilesFileThumb v-if="s.file ?? s.preview" :file="(s.file ?? s.preview)!" compact />
											<span v-else class="size-full grid place-items-center bg-elevated text-muted">
												<UIcon :name="s.kind === 'folder' ? 'i-lucide-folder' : 'i-lucide-files'" class="size-5" />
											</span>
											<span v-if="s.kind !== 'file' && (s.file ?? s.preview)" class="absolute bottom-0 end-0 grid place-items-center size-4 rounded-tl-sm bg-default text-muted" data-testid="share-kind">
												<UIcon :name="s.kind === 'folder' ? 'i-lucide-folder' : 'i-lucide-files'" class="size-3" />
											</span>
										</span>
										<span class="min-w-0 flex flex-col">
											<span class="truncate" :class="[s.active ? 'text-highlighted font-medium' : 'text-muted', { 'group-hover:underline': libraryLink(s) }]" :title="linkTitle(s)" data-testid="share-title">{{ linkTitle(s) }}</span>
											<span class="truncate text-meta text-muted" data-testid="share-identity">
												<span v-if="s.name" class="text-default font-medium">{{ s.name }} · </span>
												<code class="text-code">{{ shortLink(s.url) }}</code> · {{ createdLabel(s.createdAt) }}
											</span>
											<span class="sm:hidden truncate text-meta text-muted">{{ accessLabel(s) }} · {{ expiresLabel(s) }}</span>
										</span>
									</component>
								</td>
								<td class="px-4 py-2 whitespace-nowrap text-muted hidden sm:table-cell">
									<span class="flex items-center gap-1.5">
										<UIcon :name="s.hasPassword ? 'i-lucide-lock' : 'i-lucide-globe'" class="size-4 shrink-0" />
										{{ accessLabel(s) }}
									</span>
								</td>
								<td class="px-4 py-2 whitespace-nowrap tabular-nums hidden sm:table-cell" :title="expiresTitle(s)">
									<UBadge v-if="shareState(s) !== 'active'" size="sm" variant="subtle" :color="shareStatus[shareState(s)].color" :icon="shareStatus[shareState(s)].icon">
										{{ t(`common.status.${shareState(s)}`) }}
									</UBadge>
									<span v-else class="inline-block text-muted first-letter:uppercase">{{ expiresLabel(s) }}</span>
								</td>
								<td class="px-4 py-2 text-end text-muted tabular-nums hidden md:table-cell" :title="s.lastAccessedAt ? t('shares.lastOpened', { date: formatDateDetail(s.lastAccessedAt) }) : undefined">
									{{ s.views }}
								</td>
								<td class="px-4 py-2 text-end text-muted tabular-nums whitespace-nowrap hidden md:table-cell">
									{{ s.maxDownloads != null ? `${s.downloads} / ${s.maxDownloads}` : s.downloads }}
								</td>
								<td class="px-3 py-2">
									<div class="flex justify-end gap-1">
										<AppIconButton v-if="s.active" icon="i-lucide-copy" size="sm" :label="t('shares.copyFor', { name: linkTitle(s) })" @click="copy(s.url)" />
										<UDropdownMenu :items="rowActions(s)" :content="{ align: 'end' }">
											<AppIconButton icon="i-lucide-ellipsis" size="sm" :label="t('shares.actionsFor', { name: linkTitle(s) })" />
										</UDropdownMenu>
									</div>
								</td>
							</tr>
						</tbody>
					</table>
				</div>

				<div v-if="links.length && !error" class="flex shrink-0 items-center justify-between gap-2 text-meta text-muted tabular-nums">
					<span data-testid="shares-showing">{{ t('shares.showing', { shown: links.length, total: Math.max(total, links.length) }) }}</span>
					<UButton v-if="nextCursor" color="neutral" variant="outline" size="sm" :loading="loadingMore" :disabled="loading" @click="loadMore">
						{{ t('files.loadMore') }}
					</UButton>
				</div>
			</div>

			<SharingShareDialog v-if="editing" v-model:open="editOpen" :target="listedShareTarget(editing)" :share="editing" @saved="saved" />

			<AppConfirmDialog
				v-model:open="revokeOpen"
				:title="t('fileDetail.revokeTitle')"
				:description="revoking ? linkTitle(revoking) : undefined"
				:ui="{ description: 'truncate' }"
				:confirm-label="t('common.revoke')"
				@confirm="revoke"
			>
				<p>{{ t('fileDetail.revokeBody') }}</p>
			</AppConfirmDialog>

			<AppConfirmDialog
				v-model:open="bulkOpen"
				:title="t('shares.bulkRevokeTitle', { n: selection.size.value }, selection.size.value)"
				:confirm-label="t('common.revoke')"
				:busy="bulkBusy"
				confirm-testid="bulk-revoke-confirm"
				@confirm="revokeSelected"
			>
				<p>{{ t('fileDetail.revokeBody') }}</p>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

const NuxtLink = resolveComponent('NuxtLink')
const toast = useToast()
const notifyError = useErrorToast()
const { t } = useI18n()
const copy = useCopyLink()

const { state, access, expiry, file, sort, search, filtered, clearFilters, query } = useSharedLinkFilters()

const counts = ref<Api.ShareCounts | null>(null)
const total = computed(() => {
	const c = counts.value
	if (!c) return 0
	return state.value === 'active' ? c.active : state.value === 'inactive' ? c.inactive : c.active + c.inactive
})

const stateItems = computed(() => shareStates.map((value) => {
	const label = t(`shares.filter.${value}`)
	const c = counts.value
	if (!c || value === 'all') return { label, value }
	return { label: t('shares.tab', { label, n: value === 'active' ? c.active : c.inactive }), value }
}))

const anyValue = 'any'
const accessItems = computed(() => [anyValue, ...shareAccesses].map(value => ({ label: t(`shares.access.${value}`), value })))
const expiryItems = computed(() => [anyValue, ...shareExpiries].map(value => ({ label: t(`shares.expiry.${value}`), value })))
const sortItems = computed(() => shareSorts.map(value => ({ label: t(`shares.sort.${value}`), value })))
const accessModel = computed({
	get: () => access.value ?? anyValue,
	set: v => access.value = v === anyValue ? undefined : v as typeof shareAccesses[number],
})
const expiryModel = computed({
	get: () => expiry.value ?? anyValue,
	set: v => expiry.value = v === anyValue ? undefined : v as typeof shareExpiries[number],
})

const { items: links, nextCursor, loading, loadingMore, error, load, loadMore, reload } = useCursorList<SharedLink, Api.ShareListPage>({
	fetch: async (cursor, signal) => (await Api.listShares({ query: { ...query.value, cursor }, signal })).data,
	key: l => l.id,
	onPage: (page) => { counts.value = page.counts },
	loadMoreError: () => t('shares.loadError'),
})

watch(query, load, { deep: true })
await load()

const fetchedName = ref<{ id: string, name: string } | null>(null)
const fileName = computed(() => {
	const id = file.value
	if (!id) return null
	return links.value.find(l => l.file?.id === id)?.file?.name ?? (fetchedName.value?.id === id ? fetchedName.value.name : null)
})
watch([file, loading], async ([id, busy]) => {
	if (!id || busy || fileName.value) return
	try {
		const { data } = await Api.getFile({ path: { id } })
		fetchedName.value = { id, name: data.name }
	}
	catch {
		// The chip keeps its generic label.
	}
}, { immediate: true })

const selectable = computed(() => links.value.filter(l => !l.revokedAt).map(l => l.id))
const selection = useFileSelection(() => selectable.value)
watch(selectable, (ids) => {
	const keep = new Set(ids)
	if ([...selection.ids.value].some(id => !keep.has(id))) selection.replace([...selection.ids.value].filter(id => keep.has(id)))
})

const allState = computed(() => {
	const n = selection.size.value
	if (!n) return false
	return n === selectable.value.length ? true : 'indeterminate' as const
})

function toggleAll() {
	if (allState.value === true) selection.clear()
	else selection.selectAll()
}

function linkTitle(s: SharedLink) {
	return shareTargetLabel(listedShareTarget(s), t)
}

/** Where the shared file or folder is in the library; a files link has no single place. */
function libraryLink(s: SharedLink) {
	if (s.kind === 'file' && s.file) return { path: '/', query: { file: s.file.id } }
	if (s.kind === 'folder' && s.folder) return { path: '/', query: { folder: s.folder.id } }
	return undefined
}

function createdLabel(iso: string) {
	const days = daysAgo(iso, accountTimeZone())
	const time = new Date(iso).toLocaleTimeString(formatLocale(), { timeStyle: 'short', timeZone: accountTimeZone() })
	if (days === 0) return t('shares.createdToday', { time })
	if (days === 1) return t('shares.createdYesterday', { time })
	return t('shares.createdOn', { date: formatCompactDate(iso) })
}

function accessLabel(s: SharedLink) {
	return t(s.hasPassword ? 'shares.passwordProtected' : 'shares.anyone')
}

function expiresLabel(s: SharedLink) {
	const state = shareState(s)
	if (state !== 'active') return t(`common.status.${state}`)
	return s.expiresAt ? formatNearDate(s.expiresAt) : t('shares.never')
}

function expiresTitle(s: SharedLink) {
	if (s.revokedAt) return t('fileDetail.revokedOn', { date: formatDateDetail(s.revokedAt) })
	if (!s.expiresAt) return undefined
	return t(s.active || Date.parse(s.expiresAt) > Date.now() ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatDateDetail(s.expiresAt) })
}

function rowActions(s: SharedLink): DropdownMenuItem[][] {
	const groups: DropdownMenuItem[][] = [
		[
			...(s.active ? [{ label: t('fileDetail.openLink'), icon: 'i-lucide-external-link', to: s.url, target: '_blank', external: true }] : []),
			...(s.kind === 'file' ? [{ label: t('shares.openFile'), icon: 'i-lucide-folder-open', to: libraryLink(s) }] : []),
			...(s.kind === 'folder' ? [{ label: t('shares.openFolder'), icon: 'i-lucide-folder-open', to: libraryLink(s) }] : []),
			...(s.revokedAt ? [] : [{ label: t('sharing.settingsTitle'), icon: 'i-lucide-settings-2', onSelect: () => { editing.value = s } }]),
		],
	]
	if (!s.revokedAt) groups.push([{ label: t('fileDetail.revokeLink'), icon: 'i-lucide-ban', color: 'error', onSelect: () => { revoking.value = s } }])
	return groups
}

const editing = ref<SharedLink | null>(null)
const editOpen = computed({
	get: () => !!editing.value,
	set: (v) => { if (!v) editing.value = null },
})

function saved(updated: Share) {
	const link = links.value.find(l => l.id === updated.id)
	if (link) Object.assign(link, updated)
	reload()
}

function markRevoked(ids: Set<string>) {
	const at = new Date().toISOString()
	let wasActive = 0
	for (const link of links.value) {
		if (!ids.has(link.id) || link.revokedAt) continue
		if (link.active) wasActive++
		link.active = false
		link.revokedAt = at
	}
	if (counts.value) counts.value = { active: counts.value.active - wasActive, inactive: counts.value.inactive + wasActive }
	if (state.value === 'active') links.value = links.value.filter(l => !ids.has(l.id))
	selection.replace([...selection.ids.value].filter(id => !ids.has(id)))
	reload()
}

const revoking = ref<SharedLink | null>(null)
const revokeOpen = computed({
	get: () => !!revoking.value,
	set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
	const link = revoking.value
	if (!link) return
	try {
		await Api.revokeShare({ path: { id: link.id } })
		markRevoked(new Set([link.id]))
		toast.add({ title: t('fileDetail.linkRevoked'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('fileDetail.revokeLinkError'), e)
	}
	finally {
		revoking.value = null
	}
}

const bulkOpen = ref(false)
const { busy: bulkBusy, run: runBulk } = useBulkRun()
watch(selection.size, (n) => {
	if (!n && !bulkBusy.value) bulkOpen.value = false
})

async function revokeSelected() {
	const ids = [...selection.ids.value]
	if (!ids.length) return
	const done = new Set<string>()
	try {
		const ran = await runBulk(ids.length, bulkBatchSize, async (onProgress) => {
			for (const batch of batches(ids, bulkBatchSize)) {
				if (done.size) onProgress(done.size)
				await Api.revokeShares({ body: { ids: batch } })
				batch.forEach(id => done.add(id))
			}
			return true
		})
		if (!ran) return
		toast.add({ title: t('shares.bulkRevoked', { n: ids.length }, ids.length), color: 'success', icon: 'i-lucide-check' })
		bulkOpen.value = false
	}
	catch (e) {
		notifyError(done.size ? t('shares.bulkRevokePartial', { n: done.size, total: ids.length }) : t('shares.bulkRevokeError'), e)
	}
	finally {
		if (done.size) markRevoked(done)
	}
}
</script>
