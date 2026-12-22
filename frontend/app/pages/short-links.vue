<template>
	<UDashboardPanel id="short-links">
		<template #header>
			<UDashboardNavbar :title="t('nav.shortLinks')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #right>
					<UButton icon="i-lucide-plus" data-testid="short-link-new" @click="createOpen = true">
						{{ t('shortLinks.new') }}
					</UButton>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<p class="text-muted max-w-2xl">
				{{ t('shortLinks.intro') }}
			</p>

			<UInput
				v-if="search || links.length || nextCursor"
				v-model="search"
				icon="i-lucide-search"
				:placeholder="t('shortLinks.search')"
				:aria-label="t('shortLinks.search')"
				class="w-full sm:w-72"
				data-testid="short-links-search"
			>
				<template v-if="search" #trailing>
					<AppIconButton icon="i-lucide-x" size="xs" variant="link" :label="t('shares.clearSearch')" @click="search = ''" />
				</template>
			</UInput>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('shortLinks.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="reload">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<UEmpty
				v-else-if="links.length === 0 && !loading && search"
				icon="i-lucide-search"
				:title="t('shortLinks.noMatches')"
				class="py-16"
			/>

			<UEmpty
				v-else-if="links.length === 0 && !loading"
				icon="i-lucide-link-2"
				:title="t('shortLinks.empty')"
				:description="t('shortLinks.emptyHelp')"
				:actions="[{ label: t('shortLinks.new'), icon: 'i-lucide-plus', onClick: () => { createOpen = true } }]"
				class="py-16"
			/>

			<div v-else class="border border-default rounded-lg overflow-x-auto">
				<table class="w-full" data-testid="short-links">
					<thead class="text-muted text-meta bg-muted">
						<tr class="border-b border-default">
							<th class="text-start font-medium px-3 py-2">
								{{ t('shortLinks.column.link') }}
							</th>
							<th class="text-start font-medium px-3 py-2">
								{{ t('shares.column.status') }}
							</th>
							<th class="text-end font-medium px-3 py-2 hidden md:table-cell">
								{{ t('shortLinks.column.clicks') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
								{{ t('shares.column.expiry') }}
							</th>
							<th class="px-3 py-2">
								<span class="sr-only">{{ t('shares.column.actions') }}</span>
							</th>
						</tr>
					</thead>
					<tbody class="divide-y divide-default">
						<tr v-for="l in links" :key="l.id" class="h-14">
							<td class="px-3 py-2 max-w-0 w-1/2">
								<code class="block text-code truncate" :class="{ 'line-through text-muted': !l.active }">{{ displayUrl(l.url) }}</code>
								<span class="block text-meta text-muted truncate" :title="l.target">{{ l.target }}</span>
							</td>
							<td class="px-3 py-2">
								<UBadge size="sm" variant="subtle" :color="linkStatus[shortLinkState(l)].color" :icon="linkStatus[shortLinkState(l)].icon">
									{{ t(`shortLinks.status.${shortLinkState(l)}`) }}
								</UBadge>
							</td>
							<td class="px-3 py-2 text-muted text-end whitespace-nowrap tabular-nums hidden md:table-cell" :title="l.lastClickedAt ? t('shortLinks.lastClicked', { date: formatDateDetail(l.lastClickedAt) }) : undefined">
								{{ l.clicks.toLocaleString() }}
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden lg:table-cell" :title="l.revokedAt || l.expiresAt ? expiryText(l, formatDateDetail) : undefined">
								{{ expiryText(l) }}
							</td>
							<td class="px-3 py-2">
								<div class="flex justify-end gap-1">
									<AppIconButton v-if="l.active" icon="i-lucide-copy" size="sm" :label="t('shortLinks.copyFor', { name: l.code })" @click="copy(l.url)" />
									<AppIconButton icon="i-lucide-external-link" size="sm" :to="l.target" target="_blank" rel="noopener noreferrer" :label="t('shortLinks.openTargetFor', { name: l.code })" />
									<AppIconButton v-if="!l.revokedAt" icon="i-lucide-ban" size="sm" color="error" :label="t('shortLinks.revokeFor', { name: l.code })" @click="revoking = l" />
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

			<SharingShortLinkDialog v-model:open="createOpen" @created="reload()" />

			<AppConfirmDialog
				v-model:open="revokeOpen"
				:title="t('shortLinks.revokeTitle')"
				:description="revoking ? displayUrl(revoking.url) : undefined"
				:ui="{ description: 'truncate' }"
				:confirm-label="t('common.revoke')"
				@confirm="revoke"
			>
				<p>{{ t('shortLinks.revokeBody') }}</p>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const toast = useToast()
const notifyError = useErrorToast()
const { t } = useI18n()
const copy = useCopyLink()

const search = ref('')
const { items: links, nextCursor, loading, loadingMore, error, load, loadMore, refresh, reload } = useCursorList<ShortLink, Api.ShortLinkPage>({
	fetch: async (cursor, signal) => (await Api.listShortLinks({ query: { cursor, q: search.value.trim() || undefined }, signal })).data,
	key: l => l.id,
	loadMoreError: () => t('shortLinks.loadError'),
})

await load()

let searchTimer: ReturnType<typeof setTimeout> | undefined
watch(search, () => {
	clearTimeout(searchTimer)
	searchTimer = setTimeout(() => reload(), 250)
})
onBeforeUnmount(() => clearTimeout(searchTimer))

const live = useLiveEvents()
live.on('short-links.changed', () => refresh())
live.onResync(() => refresh())
// Clicks and expiry change without live events, so poll even while connected.
useVisiblePoll(refresh, 30_000)

const createOpen = ref(false)

function displayUrl(url: string) {
	return url.replace(/^https?:\/\//, '')
}

function expiryText(l: ShortLink, format: (iso: string) => string = formatDate) {
	if (l.revokedAt) return t('fileDetail.revokedOn', { date: format(l.revokedAt) })
	if (!l.expiresAt) return t('sharing.noExpiry')
	return t(new Date(l.expiresAt) > new Date() ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: format(l.expiresAt) })
}

const revoking = ref<ShortLink | null>(null)
const revokeOpen = computed({
	get: () => !!revoking.value,
	set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
	const link = revoking.value
	if (!link) return
	try {
		await Api.revokeShortLink({ path: { id: link.id } })
		link.active = false
		link.revokedAt = new Date().toISOString()
		toast.add({ title: t('shortLinks.revoked'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('shortLinks.revokeError'), e)
	}
	finally {
		revoking.value = null
	}
}
</script>
