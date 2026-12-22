<template>
	<UDashboardPanel id="trash">
		<template #header>
			<UDashboardNavbar :title="t('nav.trash')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #right>
					<div v-if="selection.size.value" class="flex items-center gap-1" role="toolbar" :aria-label="t('bulk.toolbar')" data-testid="bulk-bar">
						<span class="px-2 text-sm font-medium text-highlighted tabular-nums whitespace-nowrap" aria-live="polite">
							{{ t('bulk.selected', { n: selection.size.value }, selection.size.value) }}
						</span>
						<UButton icon="i-lucide-undo-2" color="neutral" variant="outline" :loading="bulkBusy" :aria-label="t('trash.restore')" data-testid="bulk-restore" @click="bulk('restore')">
							<span class="hidden sm:inline">{{ t('trash.restore') }}</span>
						</UButton>
						<UButton icon="i-lucide-trash-2" color="error" variant="ghost" :disabled="bulkBusy" :aria-label="t('trash.deleteForever')" data-testid="bulk-delete" @click="bulkDeleteOpen = true">
							<span class="hidden sm:inline">{{ t('trash.deleteForever') }}</span>
						</UButton>
						<AppIconButton icon="i-lucide-x" :label="t('bulk.clear')" @click="selection.clear()" />
					</div>
					<UButton v-else-if="count > 0" icon="i-lucide-trash-2" color="error" variant="outline" @click="emptyOpen = true">
						{{ t('trash.emptyTrash') }}
					</UButton>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<div class="max-w-2xl space-y-1">
				<p v-if="count > 0" class="text-highlighted font-medium tabular-nums" data-testid="trash-summary">
					{{ t('trash.summary', { n: count, size: formatBytes(totalSize) }, count) }}
				</p>
				<p class="text-muted">
					{{ retentionDays ? t('trash.intro', { days: retentionDays }, retentionDays) : t('trash.introOff') }}
				</p>
			</div>

			<UAlert v-if="error" color="error" variant="subtle" :title="t('trash.loadError')" :description="problemMessage(error)">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="load">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<UEmpty
				v-else-if="items.length === 0 && !loading"
				icon="i-lucide-trash-2"
				:title="t('trash.empty')"
				:description="t('trash.emptyHelp')"
				:actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
				class="py-16"
			/>

			<div v-else class="border border-default rounded-lg overflow-x-auto">
				<table class="w-full" data-testid="trash-items">
					<thead class="text-muted text-meta bg-muted">
						<tr class="border-b border-default">
							<th class="w-px ps-3 py-2">
								<UCheckbox
									:model-value="allSelected ? true : selection.size.value ? 'indeterminate' : false"
									:aria-label="t('bulk.selectAll')"
									@update:model-value="allSelected ? selection.clear() : selection.selectAll()"
								/>
							</th>
							<th class="text-start font-medium px-3 py-2">
								{{ t('trash.column.file') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden md:table-cell">
								{{ t('trash.column.deleted') }}
							</th>
							<th class="text-start font-medium px-3 py-2 hidden md:table-cell">
								{{ t('trash.column.purge') }}
							</th>
							<th class="text-end font-medium px-3 py-2 hidden lg:table-cell">
								{{ t('trash.column.size') }}
							</th>
							<th class="px-3 py-2">
								<span class="sr-only">{{ t('trash.column.actions') }}</span>
							</th>
						</tr>
					</thead>
					<tbody class="divide-y divide-default">
						<tr v-for="item in items" :key="item.id" class="h-14" :class="{ 'bg-elevated': selection.has(item.id) }">
							<td class="w-px ps-3 py-2">
								<UCheckbox
									:model-value="selection.has(item.id)"
									:aria-label="t('bulk.selectFile', { name: item.name })"
									data-testid="trash-check"
									@click.capture="checkShift = $event.shiftKey"
									@update:model-value="onCheck(item.id)"
								/>
							</td>
							<td class="px-3 py-2 max-w-0 w-1/2">
								<div class="flex items-center gap-2 min-w-0">
									<UIcon :name="item.kind === 'folder' ? 'i-lucide-folder' : fileIcon(item.mimeType ?? '')" class="size-4 shrink-0 text-muted" />
									<span class="truncate" :title="item.name">{{ item.name }}</span>
								</div>
								<p v-if="item.kind === 'folder'" class="text-meta text-muted ps-6">
									{{ t('trash.folderContents', { n: item.fileCount, size: formatBytes(item.size) }, item.fileCount) }}
								</p>
								<p v-if="item.revokedShares" class="text-meta text-muted ps-6 flex items-center gap-1">
									<UIcon name="i-lucide-link-2-off" class="size-3.5 shrink-0" />
									{{ t('trash.revokedLinks', item.revokedShares) }}
								</p>
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
								<AppTime :value="item.trashedAt" />
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
								<AppTime :value="item.purgeAt" />
							</td>
							<td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums text-end hidden lg:table-cell">
								{{ formatBytes(item.size) }}
							</td>
							<td class="px-3 py-2">
								<div class="flex justify-end gap-1">
									<UButton
										icon="i-lucide-undo-2"
										size="sm"
										color="neutral"
										variant="outline"
										:loading="busy === item.id"
										:aria-label="t('trash.restoreFor', { name: item.name })"
										@click="restore(item)"
									>
										<span class="hidden sm:inline">{{ t('trash.restore') }}</span>
									</UButton>
									<AppIconButton
										icon="i-lucide-trash-2"
										size="sm"
										color="error"
										:disabled="busy === item.id"
										:label="t('trash.deleteFor', { name: item.name })"
										@click="deleting = item"
									/>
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

			<AppConfirmDialog
				v-model:open="deleteOpen"
				:title="t('trash.deleteTitle')"
				:confirm-label="t('trash.deleteForever')"
				:busy="!!deleting && busy === deleting.id"
				@confirm="remove"
			>
				<i18n-t keypath="trash.deleteBody" tag="p" class="text-sm">
					<template #name>
						<strong class="break-all">{{ deleting?.name }}</strong>
					</template>
				</i18n-t>
			</AppConfirmDialog>

			<AppConfirmDialog
				v-model:open="bulkDeleteOpen"
				:title="t('trash.deleteTitle')"
				:confirm-label="t('trash.deleteForever')"
				:busy="bulkBusy"
				confirm-testid="bulk-delete-confirm"
				@confirm="bulk('delete')"
			>
				<p class="text-sm">
					{{ t('bulk.trashDeleteBody', { n: selection.size.value }, selection.size.value) }}
				</p>
			</AppConfirmDialog>

			<AppConfirmDialog v-model:open="emptyOpen" :title="t('trash.emptyTitle')" :confirm-label="t('trash.emptyTrash')" :busy="emptying" @confirm="empty">
				<p class="text-sm">
					{{ t('trash.emptyBody', { n: count }, count) }}
				</p>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const toast = useToast()
const notifyError = useErrorToast()
const { refresh: refreshFolders } = useFolders()
const { t } = useI18n()

const count = ref(0)
const totalSize = ref(0)
const retentionDays = ref(0)
const busy = ref<string | null>(null)

const { items, nextCursor, loading, loadingMore, error, load, loadMore } = useCursorList<TrashItem, TrashPage>({
	fetch: async (cursor, signal) => (await Api.listTrash({ query: { cursor }, signal })).data,
	key: i => i.id,
	onPage: (page) => {
		count.value = page.count
		totalSize.value = page.totalSize
		retentionDays.value = page.retentionDays
	},
	loadMoreError: () => t('trash.loadError'),
})

await load()

const selection = useFileSelection(() => items.value.map(i => i.id))
const selectedItems = computed(() => items.value.filter(i => selection.has(i.id)))
const allSelected = computed(() => items.value.length > 0 && items.value.every(i => selection.has(i.id)))
const { busy: bulkBusy, sendAll } = useBulkRun()
const bulkDeleteOpen = ref(false)
const checkShift = ref(false)

function onCheck(id: string) {
	if (checkShift.value) selection.range(id, true)
	else selection.toggle(id)
	checkShift.value = false
}

async function bulk(action: 'restore' | 'delete') {
	const chosen = selectedItems.value
	try {
		const result = await sendAll(chosen.map(i => i.id), ids => Api.bulkTrash({ body: { action, ids } }))
		if (!result) return
		const done = new Set(result.items.filter(i => i.ok).map(i => i.id))
		drop(chosen.filter(i => done.has(i.id)))
		if (action === 'restore' && chosen.some(i => i.kind === 'folder')) await refreshFolders().catch(() => {})
		bulkToast(
			toast, t, result,
			t(action === 'restore' ? 'bulk.restored' : 'bulk.deletedForGood', { n: result.succeeded }, result.succeeded),
			action === 'restore' ? t('trash.restoredHelp') : '',
		)
	}
	catch (e) {
		notifyError(t('bulk.error'), e)
	}
	finally {
		bulkDeleteOpen.value = false
	}
}

function drop(gone: TrashItem[]) {
	const ids = new Set(gone.map(i => i.id))
	items.value = items.value.filter(i => !ids.has(i.id))
	selection.replace([...selection.ids.value].filter(id => !ids.has(id)))
	count.value = Math.max(0, count.value - gone.length)
	totalSize.value = Math.max(0, totalSize.value - gone.reduce((sum, i) => sum + i.size, 0))
}

async function restore(item: TrashItem) {
	busy.value = item.id
	try {
		await Api.restoreTrashItem({ path: { id: item.id } })
		drop([item])
		const folder = item.kind === 'folder'
		if (folder) await refreshFolders().catch(() => {})
		toast.add({
			title: t(folder ? 'trash.folderRestored' : 'trash.restored'),
			description: t(folder ? 'trash.folderRestoredHelp' : 'trash.restoredHelp'),
			color: 'success',
			icon: 'i-lucide-check',
			actions: [{ label: t('trash.open'), color: 'neutral', variant: 'outline', to: { path: '/', query: folder ? { folder: item.id } : { file: item.id } } }],
		})
	}
	catch (e) {
		notifyError(t('trash.restoreError'), e)
	}
	finally {
		busy.value = null
	}
}

const deleting = ref<TrashItem | null>(null)
const deleteOpen = computed({
	get: () => !!deleting.value,
	set: (v) => { if (!v) deleting.value = null },
})

async function remove() {
	const item = deleting.value
	if (!item) return
	busy.value = item.id
	try {
		await Api.deleteTrashItem({ path: { id: item.id } })
		drop([item])
		toast.add({ title: t('trash.deleted'), description: item.name, color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('trash.deleteError'), e)
	}
	finally {
		busy.value = null
		deleting.value = null
	}
}

const emptyOpen = ref(false)
const emptying = ref(false)

async function empty() {
	emptying.value = true
	try {
		await Api.emptyTrash()
		emptyOpen.value = false
		selection.clear()
		toast.add({ title: t('trash.emptied'), color: 'success', icon: 'i-lucide-check' })
		await load()
	}
	catch (e) {
		notifyError(t('trash.emptyError'), e)
	}
	finally {
		emptying.value = false
	}
}
</script>
