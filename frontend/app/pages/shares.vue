<template>
	<UDashboardPanel id="shares">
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
			<p class="text-muted max-w-2xl">
				{{ t('shares.intro') }}
			</p>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('shares.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="load">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<UEmpty
				v-else-if="links.length === 0 && !loading"
				icon="i-lucide-link"
				:title="t(state === 'active' ? 'shares.emptyActive' : 'shares.empty')"
				:description="t('shares.emptyHelp')"
				:actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
				class="py-16"
			/>

			<div v-else class="border border-default rounded-lg overflow-x-auto">
				<table class="w-full" data-testid="shared-links">
					<thead class="text-muted text-meta bg-muted">
						<tr class="border-b border-default">
							<th class="text-start font-medium px-3 py-2">
								{{ t('shares.column.file') }}
							</th>
							<th class="text-start font-medium px-3 py-2">
								{{ t('shares.column.status') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden md:table-cell">
								{{ t('shares.column.created') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
								{{ t('shares.column.expiry') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden xl:table-cell">
								{{ t('shares.column.activity') }}
							</th>
							<th class="px-3 py-2">
								<span class="sr-only">{{ t('shares.column.actions') }}</span>
							</th>
						</tr>
					</thead>
					<tbody class="divide-y divide-default">
						<tr v-for="s in links" :key="s.id" class="h-14">
							<td class="px-3 py-2 max-w-0 w-1/2">
								<NuxtLink :to="{ path: '/', query: { file: s.file.id } }" class="flex items-center gap-2 min-w-0 rounded-sm hover:text-highlighted">
									<UIcon :name="fileIcon(s.file.mimeType)" class="size-4 shrink-0 text-muted" />
									<span class="truncate" :title="s.file.name">{{ s.file.name }}</span>
								</NuxtLink>
								<div class="flex items-center gap-1.5 min-w-0 ps-6">
									<UIcon v-if="s.hasPassword" name="i-lucide-lock" class="size-3.5 shrink-0 text-muted" :aria-label="t('sharing.passwordProtected')" />
									<code class="block text-code text-muted truncate" :class="{ 'line-through': !s.active }">{{ s.url }}</code>
								</div>
							</td>
							<td class="px-3 py-2">
								<UBadge size="sm" variant="subtle" :color="shareStatus[shareState(s)].color" :icon="shareStatus[shareState(s)].icon">
									{{ t(`common.status.${shareState(s)}`) }}
								</UBadge>
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
								{{ formatDate(s.createdAt) }}
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden lg:table-cell">
								{{ expiryText(s) }}
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden xl:table-cell">
								{{ shareActivity(s) }}
							</td>
							<td class="px-3 py-2">
								<div class="flex justify-end gap-1">
									<UButton v-if="!s.revokedAt" icon="i-lucide-settings-2" size="sm" color="neutral" variant="ghost" :aria-label="t('shares.settingsFor', { name: s.file.name })" @click="editing = s" />
									<UButton v-if="s.active" icon="i-lucide-copy" size="sm" color="neutral" variant="ghost" :aria-label="t('shares.copyFor', { name: s.file.name })" @click="copy(s.url)" />
									<UButton v-if="!s.revokedAt" icon="i-lucide-ban" size="sm" color="error" variant="ghost" :aria-label="t('shares.revokeFor', { name: s.file.name })" @click="revoking = s" />
								</div>
							</td>
						</tr>
					</tbody>
				</table>
			</div>

			<div v-if="nextCursor && !error" class="flex justify-center">
				<UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
					{{ t('files.loadMore') }}
				</UButton>
			</div>

			<SharingShareDialog v-if="editing" v-model:open="editOpen" :file="editing.file" :share="editing" @saved="saved" />

			<AppConfirmDialog
				v-model:open="revokeOpen"
				:title="t('fileDetail.revokeTitle')"
				:description="revoking?.file.name"
				:ui="{ description: 'truncate' }"
				:confirm-label="t('common.revoke')"
				@confirm="revoke"
			>
				<p>{{ t('fileDetail.revokeBody') }}</p>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const route = useRoute()
const router = useRouter()
const toast = useToast()
const notifyError = useErrorToast()
const { t } = useI18n()
const copy = useCopyLink()

const states = ['active', 'inactive', 'all'] as const
type StateFilter = typeof states[number]
const stateItems = computed(() => states.map(value => ({ label: t(`shares.filter.${value}`), value })))
const state = computed<StateFilter>({
	get: () => states.includes(route.query.state as StateFilter) ? route.query.state as StateFilter : 'active',
	set: v => router.replace({ query: { ...route.query, state: v === 'active' ? undefined : v } }),
})

const { items: links, nextCursor, loading, loadingMore, error, load, loadMore } = useCursorList<SharedLink, Api.ShareListPage>({
	fetch: async (cursor, signal) => (await Api.listShares({ query: { state: state.value, cursor }, signal })).data,
	key: l => l.id,
	loadMoreError: () => t('shares.loadError'),
})

watch(state, load)
await load()

const shareActivity = useShareActivity()

const editing = ref<SharedLink | null>(null)
const editOpen = computed({
	get: () => !!editing.value,
	set: (v) => { if (!v) editing.value = null },
})

function saved(updated: Share) {
	const link = links.value.find(l => l.id === updated.id)
	if (link) Object.assign(link, updated)
}

function expiryText(s: SharedLink) {
	if (s.revokedAt) return t('fileDetail.revokedOn', { date: formatDate(s.revokedAt) })
	if (!s.expiresAt) return t('sharing.noExpiry')
	return t(s.active ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatDate(s.expiresAt) })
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
		link.active = false
		link.revokedAt = new Date().toISOString()
		if (state.value === 'active') links.value = links.value.filter(l => l.id !== link.id)
		toast.add({ title: t('fileDetail.linkRevoked'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('fileDetail.revokeLinkError'), e)
	}
	finally {
		revoking.value = null
	}
}
</script>
