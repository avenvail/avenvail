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
			<div class="max-w-2xl space-y-1">
				<p v-if="total > 0" class="text-highlighted font-medium tabular-nums" data-testid="duplicates-summary">
					{{ t('duplicates.summary', { n: total, size: formatBytes(totalWasted) }, total) }}
				</p>
				<p class="text-muted">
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

			<UEmpty
				v-else-if="items.length === 0 && !loading"
				icon="i-lucide-copy-check"
				:title="t('duplicates.empty')"
				:description="t('duplicates.emptyHelp')"
				:actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
				class="py-16"
			/>

			<ul v-else class="space-y-3" data-testid="duplicate-groups">
				<li v-for="group in items" :key="group.sha256" class="border border-default rounded-lg overflow-hidden">
					<div class="flex flex-wrap items-center gap-x-3 gap-y-1 px-3 py-2 bg-muted border-b border-default">
						<p class="flex-1 min-w-0 text-sm tabular-nums">
							<span class="font-medium text-highlighted">{{ t('duplicates.copies', group.count) }}</span>
							<span class="text-muted"> · {{ t('duplicates.each', { size: formatBytes(group.size) }) }} · {{ t('duplicates.wasted', { size: formatBytes(group.wasted) }) }}</span>
						</p>
						<UButton
							size="xs" color="neutral" variant="outline" icon="i-lucide-trash-2"
							:loading="busy === group.sha256"
							data-testid="trash-extras"
							@click="confirm(group)"
						>
							{{ t('duplicates.keepOldest') }}
						</UButton>
					</div>
					<ul class="divide-y divide-default">
						<li v-for="(f, i) in group.files" :key="f.id" class="flex items-center gap-3 px-3 h-11">
							<NuxtLink :to="fileLocation(f)" class="flex items-center gap-2 min-w-0 flex-1 hover:text-highlighted">
								<span class="truncate" :title="f.name">{{ f.name }}</span>
								<UBadge v-if="i === 0" :label="t('duplicates.oldest')" color="neutral" variant="subtle" size="sm" class="shrink-0" />
							</NuxtLink>
							<span class="hidden md:flex items-center gap-1 min-w-0 max-w-[40%] text-meta text-muted">
								<UIcon :name="f.folderId ? 'i-lucide-folder' : 'i-lucide-files'" class="size-3.5 shrink-0" />
								<span class="truncate">{{ folderName(f.folderId) }}</span>
							</span>
							<span class="hidden sm:block shrink-0 text-meta text-muted tabular-nums">{{ formatDate(f.createdAt) }}</span>
							<UButton
								icon="i-lucide-trash-2" size="xs" color="neutral" variant="ghost"
								:disabled="busy === group.sha256"
								:aria-label="t('duplicates.trashFile', { name: f.name })"
								@click="confirm(group, f)"
							/>
						</li>
					</ul>
					<p v-if="group.count > group.files.length" class="px-3 py-2 text-meta text-muted border-t border-default">
						{{ t('duplicates.moreFiles', group.count - group.files.length) }}
					</p>
				</li>
			</ul>

			<div v-if="nextCursor && !error" class="flex justify-center">
				<UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
					{{ t('files.loadMore') }}
				</UButton>
			</div>

			<AppConfirmDialog
				v-model:open="confirmOpen"
				:title="pending?.file ? t('duplicates.trashFileTitle') : t('duplicates.keepOldestTitle', pending?.ids.length ?? 0)"
				:confirm-label="t('fileDetail.moveToTrash')"
				:busy="!!busy"
				confirm-testid="confirm-trash-copies"
				@confirm="run"
			>
				<i18n-t v-if="pending?.file" keypath="duplicates.trashFileBody" tag="p" class="text-sm">
					<template #name>
						<strong class="break-all">{{ pending.file.name }}</strong>
					</template>
				</i18n-t>
				<i18n-t v-else-if="pending" keypath="duplicates.keepOldestBody" tag="p" class="text-sm">
					<template #name>
						<strong class="break-all">{{ pending.group.files[0]!.name }}</strong>
					</template>
				</i18n-t>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

const { t } = useI18n()

const { items, nextCursor, loading, loadingMore, error, load, loadMore, total, totalWasted, busy, trash } = useDuplicates()
const { path, ensure } = useFolders()
ensure().catch(() => {})

await load()

const folderName = (id: string | null) => {
	const parts = path(id)
	return parts.length ? parts.map(p => p.name).join(' / ') : t('files.title')
}

const pending = ref<{ group: Api.DuplicateGroup, ids: string[], file?: Api.CopyItem } | null>(null)
const confirmOpen = computed({
	get: () => !!pending.value,
	set: (v) => { if (!v) pending.value = null },
})

function confirm(group: Api.DuplicateGroup, file?: Api.CopyItem) {
	pending.value = { group, ids: file ? [file.id] : group.files.slice(1).map(f => f.id), file }
}

async function run() {
	const p = pending.value
	if (!p) return
	await trash(p.group, p.ids)
	pending.value = null
}
</script>
