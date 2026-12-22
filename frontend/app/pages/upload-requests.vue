<template>
	<UDashboardPanel id="upload-requests">
		<template #header>
			<UDashboardNavbar :title="t('nav.uploadRequests')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #right>
					<UButton icon="i-lucide-plus" @click="createOpen = true">
						{{ t('uploadRequests.new') }}
					</UButton>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<p class="text-muted max-w-2xl">
				{{ t('uploadRequests.intro') }}
			</p>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('uploadRequests.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="load">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<UEmpty
				v-else-if="links.length === 0 && !loading"
				icon="i-lucide-inbox"
				:title="t('uploadRequests.empty')"
				:description="t('uploadRequests.emptyHelp')"
				:actions="[{ label: t('uploadRequests.new'), icon: 'i-lucide-plus', onClick: () => { createOpen = true } }]"
				class="py-16"
			/>

			<div v-else class="border border-default rounded-lg overflow-x-auto">
				<table class="w-full" data-testid="upload-requests">
					<thead class="text-muted text-meta bg-muted">
						<tr class="border-b border-default">
							<th class="text-start font-medium px-3 py-2">
								{{ t('uploadRequests.column.request') }}
							</th>
							<th class="text-start font-medium px-3 py-2">
								{{ t('shares.column.status') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden md:table-cell">
								{{ t('uploadRequests.column.received') }}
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
								<span class="block truncate" :title="l.title">{{ l.title }}</span>
								<code class="block text-code text-muted truncate" :class="{ 'line-through': !l.active }">{{ l.url }}</code>
							</td>
							<td class="px-3 py-2">
								<UBadge size="sm" variant="subtle" :color="shareStatus[uploadLinkState(l)].color" :icon="shareStatus[uploadLinkState(l)].icon">
									{{ t(`uploadRequests.status.${uploadLinkState(l)}`) }}
								</UBadge>
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
								{{ receivedText(l) }}
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden lg:table-cell" :title="l.revokedAt || l.expiresAt ? expiryText(l, formatDateDetail) : undefined">
								{{ expiryText(l) }}
							</td>
							<td class="px-3 py-2">
								<div class="flex justify-end gap-1">
									<AppIconButton
										icon="i-lucide-folder-open" size="sm"
										:to="{ path: '/', query: l.folderId ? { folder: l.folderId } : {} }" :label="t('uploadRequests.openFolderFor', { name: l.title })"
									/>
									<AppIconButton v-if="l.active" icon="i-lucide-copy" size="sm" :label="t('uploadRequests.copyFor', { name: l.title })" @click="copy(l.url)" />
									<AppIconButton v-if="!l.revokedAt" icon="i-lucide-ban" size="sm" color="error" :label="t('uploadRequests.revokeFor', { name: l.title })" @click="revoking = l" />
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

			<SharingUploadLinkDialog v-model:open="createOpen" @created="links.unshift($event)" />

			<AppConfirmDialog
				v-model:open="revokeOpen"
				:title="t('uploadRequests.revokeTitle')"
				:description="revoking?.title"
				:ui="{ description: 'truncate' }"
				:confirm-label="t('common.revoke')"
				@confirm="revoke"
			>
				<p>{{ t('uploadRequests.revokeBody') }}</p>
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

const { items: links, nextCursor, loading, loadingMore, error, load, loadMore, refresh } = useCursorList<UploadLink, Api.UploadLinkPage>({
	fetch: async (cursor, signal) => (await Api.listUploadLinks({ query: { cursor }, signal })).data,
	key: l => l.id,
	loadMoreError: () => t('uploadRequests.loadError'),
})

await load()

const live = useLiveEvents()
live.on('upload-links.changed', () => refresh())
live.onResync(() => refresh())
useFallbackPoll(refresh, 30_000)

const createOpen = ref(false)

function receivedText(l: UploadLink) {
	const files = l.maxFiles != null
		? t('uploadRequests.filesOf', { n: l.files, max: l.maxFiles }, l.maxFiles)
		: t('uploadRequests.files', { n: l.files }, l.files)
	const bytes = l.maxTotalBytes != null
		? t('uploadRequests.bytesOf', { size: formatBytes(l.bytes), max: formatBytes(l.maxTotalBytes) })
		: l.files ? formatBytes(l.bytes) : null
	return [files, bytes, l.arriving ? t('uploadRequests.arriving', { n: l.arriving }) : null].filter(Boolean).join(' · ')
}

function expiryText(l: UploadLink, format: (iso: string) => string = formatDate) {
	if (l.revokedAt) return t('fileDetail.revokedOn', { date: format(l.revokedAt) })
	if (!l.expiresAt) return t('sharing.noExpiry')
	return t(new Date(l.expiresAt) > new Date() ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: format(l.expiresAt) })
}

const revoking = ref<UploadLink | null>(null)
const revokeOpen = computed({
	get: () => !!revoking.value,
	set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
	const link = revoking.value
	if (!link) return
	try {
		await Api.revokeUploadLink({ path: { id: link.id } })
		link.active = false
		link.revokedAt = new Date().toISOString()
		toast.add({ title: t('uploadRequests.revoked'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('uploadRequests.revokeError'), e)
	}
	finally {
		revoking.value = null
	}
}
</script>
