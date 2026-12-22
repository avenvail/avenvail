<template>
	<UDashboardPanel
		id="files"
		:ui="{ body: 'p-0 sm:p-0 gap-0 sm:gap-0 flex-row overflow-hidden' }"
		@dragenter.prevent="onDragEnter"
		@dragover.prevent
		@dragleave="onDragLeave"
		@drop.prevent="onDrop"
	>
		<template #header>
			<UDashboardNavbar :title="t('files.title')" :ui="{ title: 'truncate' }">
				<template #leading>
					<UDashboardSidebarCollapse />
					<AppIconButton v-if="!(treeWide && explorerOpen)" icon="i-lucide-panel-left-open" :label="t('folders.showTree')" @click="toggleExplorer" />
				</template>
				<template #right>
					<div v-if="selection.size.value" class="flex items-center gap-1" role="toolbar" :aria-label="t('bulk.toolbar')" data-testid="bulk-bar">
						<span class="px-2 text-sm font-medium text-highlighted tabular-nums whitespace-nowrap" data-testid="bulk-count" aria-live="polite">
							{{ t('bulk.selected', { n: selection.size.value }, selection.size.value) }}
						</span>
						<UButton icon="i-lucide-link" color="neutral" variant="ghost" :aria-label="t('sharing.share')" data-testid="bulk-share" @click="shareSelection">
							<span class="hidden md:inline">{{ t('sharing.share') }}</span>
						</UButton>
						<UButton icon="i-lucide-download" color="neutral" variant="ghost" :loading="archive.busy.value" :aria-label="t('bulk.download')" data-testid="bulk-download" @click="downloadSelection">
							<span class="hidden md:inline">{{ t('bulk.download') }}</span>
						</UButton>
						<UButton icon="i-lucide-folder-input" color="neutral" variant="ghost" :disabled="bulkBusy" :aria-label="t('move.action')" data-testid="bulk-move" @click="bulkMove">
							<span class="hidden md:inline">{{ t('move.action') }}</span>
						</UButton>
						<UPopover v-model:open="tagMenuOpen" :content="{ align: 'end' }">
							<UButton icon="i-lucide-tags" color="neutral" variant="ghost" :disabled="bulkBusy" :aria-label="t('bulk.manageTags')" data-testid="bulk-tag">
								<span class="hidden md:inline">{{ t('bulk.manageTags') }}</span>
							</UButton>
							<template #content>
								<UCommandPalette
									v-model:search-term="tagSearch"
									:groups="tagGroups"
									:placeholder="t('bulk.tagSearch')"
									:fuse="{ resultLimit: 50 }"
									class="w-64 max-h-72"
									data-testid="bulk-tag-menu"
								>
									<template #empty>
										{{ t('bulk.noTags') }}
									</template>
								</UCommandPalette>
							</template>
						</UPopover>
						<UDropdownMenu :items="bulkMenu" :content="{ align: 'end' }">
							<AppIconButton icon="i-lucide-ellipsis" :label="t('bulk.moreActions')" data-testid="bulk-more" />
						</UDropdownMenu>
						<AppIconButton :kbds="['escape']" icon="i-lucide-x" :label="t('bulk.clear')" data-testid="bulk-clear" @click="selection.clear()" />
					</div>
					<template v-else>
						<UButton
							icon="i-lucide-folder-plus" color="neutral" variant="outline"
							:aria-label="t('folders.new')" @click="newFolder(folderId)"
						>
							<span class="hidden sm:inline">{{ t('folders.new') }}</span>
						</UButton>
						<UButton
							icon="i-lucide-file-code" color="neutral" variant="outline"
							:aria-label="t('files.newPaste')" data-testid="new-paste" @click="openPaste()"
						>
							<span class="hidden sm:inline">{{ t('files.newPaste') }}</span>
						</UButton>
						<UButton icon="i-lucide-upload" @click="picker?.click()">
							{{ t('files.upload') }}
						</UButton>
					</template>
				</template>
			</UDashboardNavbar>
			<AppUpdateCheckNotice />
			<AccountTimeZoneNotice v-if="me?.timeZoneNoticePending && !me.timeZone" />
		</template>

		<template #body>
			<input ref="picker" type="file" multiple class="hidden" data-testid="file-input" @change="onPick">
			<aside
				v-if="treeWide && explorerOpen"
				class="shrink-0 bg-default border-e border-default"
				:style="{ width: `${explorerWidth}px` }"
				:aria-label="t('nav.folders')"
			>
				<FilesFolderTree :menu="folderMenu" hideable @hide="explorerOpen = false" @create="newFolder($event)" />
			</aside>
			<div
				v-if="treeWide && explorerOpen"
				role="separator"
				aria-orientation="vertical"
				tabindex="0"
				:aria-label="t('folders.resize')"
				:aria-valuenow="explorerWidth"
				:aria-valuemin="explorerMin"
				:aria-valuemax="explorerMax"
				class="w-1 -ms-1 shrink-0 cursor-col-resize z-10 hover:bg-primary/40 focus-visible:bg-primary/60 focus-visible:outline-none transition-colors"
				@pointerdown.prevent="startResize"
				@dblclick="resizeExplorer(240)"
				@keydown="onResizeKey"
			/>

			<div ref="workspace" class="flex-1 min-w-0 overflow-y-auto p-4 sm:p-6 [--workspace-pad:1rem] sm:[--workspace-pad:1.5rem] flex flex-col gap-4" :class="{ 'pb-40 sm:pb-40': uploads.jobs.value.length }" :style="gutter ? { paddingInlineEnd: `max(0px, calc(var(--workspace-pad) - ${gutter}px))` } : undefined" @dblclick="onDoubleClick">
				<nav v-if="folderId" :aria-label="t('folders.breadcrumb')" class="-mb-1">
					<ol class="flex flex-wrap items-center gap-1 text-sm min-w-0" data-testid="breadcrumb">
						<li v-for="(item, i) in breadcrumb" :key="i" class="flex items-center gap-1 min-w-0">
							<UIcon v-if="i > 0" name="i-lucide-chevron-right" class="size-4 shrink-0 text-dimmed" />
							<span v-if="i === breadcrumb.length - 1" class="truncate text-highlighted font-medium" aria-current="page">{{ item.label }}</span>
							<NuxtLink
								v-else
								:to="item.to"
								class="truncate rounded-sm px-1 text-muted hover:text-highlighted"
								:class="{ 'ring-2 ring-primary': dropTarget === (i === 0 ? 'root' : path(folderId)[i - 1]?.id) }"
								@dragover="onFolderDragOver($event, i === 0 ? null : path(folderId)[i - 1]!.id)"
								@dragleave="dropTarget = null"
								@drop.prevent.stop="onFolderDrop($event, i === 0 ? null : path(folderId)[i - 1]!.id)"
							>
								{{ item.label }}
							</NuxtLink>
						</li>
					</ol>
				</nav>

				<div class="flex flex-col gap-4">
					<div class="min-w-0">
						<h2 class="text-2xl font-semibold text-highlighted truncate" data-testid="folder-heading">
							{{ currentFolder?.name ?? t('folders.allFiles') }}
						</h2>
						<p class="text-meta text-muted tabular-nums mt-0.5" data-testid="result-count">
							{{ countLine }}
						</p>
					</div>
					<div class="flex flex-wrap items-center gap-2">
						<UInput
							v-model="search" icon="i-lucide-search" :placeholder="t(folderId ? 'files.searchFolder' : 'files.searchAll')" :aria-label="t('files.searchLabel')"
							class="w-full sm:w-auto sm:flex-1 sm:min-w-44 sm:max-w-md" :ui="{ base: 'ring-default' }" data-testid="file-search"
						/>
						<UPopover v-model:open="builderOpen" :content="{ align: 'start' }">
							<UButton icon="i-lucide-list-filter" color="neutral" variant="outline" :label="t('search.filters')" data-testid="filters-button">
								<template v-if="filterParts.length" #trailing>
									<UBadge :label="String(filterParts.length)" size="sm" color="neutral" variant="soft" class="tabular-nums" />
								</template>
							</UButton>
							<template #content>
								<FilesFilterBuilder ref="builder" :q="parsed.q" :parts="parsed.parts" @change="search = $event" />
								<div v-if="!filtered" class="border-t border-default px-3 py-2.5">
									<UCheckbox v-model="includeSubfoldersFilter" size="sm" :label="t('files.includeSubfolders')" :description="t('files.includeSubfoldersHint')" data-testid="include-subfolders-option" />
								</div>
							</template>
						</UPopover>
						<USelect v-model="sort" :items="sortOptions" :aria-label="t('files.sortLabel')" class="w-44 sm:ms-auto" :ui="{ base: 'ring-default' }" />
						<div class="flex rounded-md border border-default p-0.5 gap-0.5" role="group" :aria-label="t('files.viewLabel')">
							<AppIconButton
								icon="i-lucide-layout-grid" size="sm" :variant="view === 'grid' ? 'soft' : 'ghost'"
								:label="t('files.gridView')" :aria-pressed="view === 'grid'" @click="view = 'grid'"
							/>
							<AppIconButton
								icon="i-lucide-list" size="sm" :variant="view === 'list' ? 'soft' : 'ghost'"
								:label="t('files.listView')" :aria-pressed="view === 'list'" @click="view = 'list'"
							/>
						</div>
					</div>
					<div v-if="filtered" class="flex flex-wrap items-center gap-2 -mt-1" data-testid="filter-bar">
						<UFieldGroup v-for="part in filterParts" :key="`${part.start}-${part.length}`" size="xs" class="max-w-full" data-testid="filter-chip">
							<UButton
								:color="part.problem ? 'error' : 'neutral'" variant="outline" :icon="part.problem ? 'i-lucide-circle-alert' : undefined" class="min-w-0 max-w-64"
								:title="part.problem ? problemText(part.problem) : undefined"
								:aria-label="part.problem ? `${chipLabel(part)}: ${problemText(part.problem)}` : t('search.editFilter', { filter: chipLabel(part) })"
								@click="builderOpen = true"
							>
								<span class="truncate">{{ chipLabel(part) }}</span>
							</UButton>
							<AppIconButton
								:color="part.problem ? 'error' : 'neutral'" variant="outline" icon="i-lucide-x" :label="t('search.removeChip', { filter: chipLabel(part) })"
								data-testid="filter-chip-remove" @click="removePart(part)"
							/>
						</UFieldGroup>
						<UCheckbox v-model="includeSubfoldersFilter" size="sm" :label="t('files.includeSubfolders')" class="px-1" data-testid="include-subfolders" />
						<UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" @click="clearFilters">
							{{ t('files.clearFilters') }}
						</UButton>
					</div>
				</div>

				<h3 v-if="subfolders.length && !error" class="text-sm font-medium text-muted -mb-2">
					{{ t('nav.folders') }}
				</h3>
				<FilesSubfolderGrid
					v-if="subfolders.length && !error"
					:folders="subfolders"
					:drop-target="dropTarget"
					:folder-menu="folderMenu"
					@drag-start="drag.startFolder"
					@drag-end="drag.end()"
					@drag-over="onFolderDragOver"
					@drag-leave="dropTarget = null"
					@drop="onFolderDrop"
				/>

				<div v-if="incoming.length && !error" class="sticky top-0 z-10 flex justify-center -my-2 pointer-events-none">
					<UButton
						size="sm" color="neutral" variant="outline" icon="i-lucide-arrow-up" class="pointer-events-auto shadow-sm bg-default" data-testid="new-files"
						@click="showNewFiles"
					>
						{{ t('files.newFiles', { n: incoming.length }, incoming.length) }}
					</UButton>
				</div>

				<h3 v-if="subfolders.length && (files.length || processing.length) && !error" class="text-sm font-medium text-muted -mb-2">
					{{ t('files.title') }}
				</h3>
				<UEmpty
					v-if="invalidSearch.length" icon="i-lucide-circle-alert" :title="t('search.invalidTitle')" :description="invalidSearch.join(' ')"
					:actions="[{ label: t('files.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]" class="py-16" data-testid="search-invalid"
				/>
				<UAlert v-else-if="error" color="error" variant="subtle" :title="t('files.loadError')" :description="problemMessage(error)">
					<template #actions>
						<UButton size="xs" color="neutral" variant="outline" @click="load">
							{{ t('common.retry') }}
						</UButton>
						<UButton v-if="folderId" size="xs" color="neutral" variant="outline" to="/">
							{{ t('folders.backToFiles') }}
						</UButton>
					</template>
				</UAlert>

				<FilesEmptyState
					v-else-if="files.length === 0 && !loading && subfolders.length === 0 && processing.length === 0"
					:filtered="filtered"
					:folder-id="folderId"
					:include-subfolders="includeSubfolders"
					@clear-filters="clearFilters"
					@search-subfolders="setFilters({ recursive: undefined })"
					@upload="picker?.click()"
					@new-folder="newFolder($event)"
				/>

				<FilesFileGrid
					v-else-if="view === 'grid' && (files.length || processing.length)"
					ref="fileGrid"
					:scroller="workspace"
					:files="files"
					:processing="processing"
					:is-selected="selection.has"
					:selected-id="selectedId"
					:multi="multi"
					:locations="locations"
					:file-menu="fileMenu"
					@open="onItemClick"
					@check="onCheckClick"
					@drag="dragFiles"
				/>

				<FilesFileTable
					v-else-if="files.length"
					ref="fileTable"
					:scroller="workspace"
					:files="files"
					:is-selected="selection.has"
					:selected-count="selection.size.value"
					:selected-id="selectedId"
					:show-location="showLocation"
					:locations="locations"
					:folder-id="folderId"
					:file-menu="fileMenu"
					@open="onItemClick"
					@check="onCheckClick"
					@drag="dragFiles"
					@toggle-all="files.every(f => selection.has(f.id)) ? selection.clear() : selection.selectAll()"
				/>

				<div v-if="nextCursor && !error" class="flex justify-center" data-testid="load-more">
					<UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
						{{ t('files.loadMore') }}
					</UButton>
				</div>
			</div>

			<div
				v-if="dragging"
				class="fixed inset-0 z-50 grid place-items-center bg-default/80 border-2 border-dashed border-primary pointer-events-none"
			>
				<p class="text-section text-highlighted">
					{{ t('files.dropToUpload') }}
				</p>
			</div>

			<USlideover v-if="!treeWide" v-model:open="treeOpen" side="left" :title="t('nav.folders')" :ui="{ content: 'max-w-xs', body: 'p-2 sm:p-2' }">
				<template #body>
					<FilesFolderTree :menu="folderMenu" @navigate="treeOpen = false" @create="treeOpen = false; newFolder($event)" />
				</template>
			</USlideover>

			<USlideover v-model:open="detailOpen" :title="t('files.detailsTitle')" :ui="{ content: 'max-w-lg' }">
				<template #content>
					<FileDetail v-if="selectedId" :id="selectedId" :automation="selectedFiles[0]?.automation" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="inspectorOpen = false" @preview="openPreview(selectedId)" />
				</template>
			</USlideover>

			<FilesUploadQueue :uploads="uploads" @open="selectedId = $event" />

			<FilesPasteDialog v-model:open="pasteOpen" :initial-text="pasteText" @create="uploads.add([$event], folderId, 'paste')" />

			<SharingShareDialog v-if="shareTarget" v-model:open="shareOpen" :target="shareTarget" />

			<FilesFolderNameDialog
				v-model:open="nameDialogOpen"
				:title="t(nameDialog?.mode === 'rename' ? 'folders.renameTitle' : nameDialog?.moveIds ? 'move.toNewTitle' : 'folders.newTitle')"
				:submit-label="t(nameDialog?.mode === 'rename' ? 'folders.rename' : nameDialog?.moveIds ? 'move.toNewSubmit' : 'folders.create')"
				:initial="nameDialog?.mode === 'rename' ? nameDialog.folder.name : ''"
				:error="nameError"
				:busy="nameBusy"
				@submit="submitName"
			/>

			<FilesMoveDialog
				v-model:open="moveOpen"
				:title="t('move.title')"
				:description="moving?.kind === 'folder' ? moving.folder.name : moving?.kind === 'files' ? t('bulk.files', { n: moving.ids.length }, moving.ids.length) : moving?.file.name"
				:current-id="moving?.kind === 'folder' ? moving.folder.parentId : moving?.kind === 'files' ? commonFolder : moving?.file.folderId ?? null"
				:blocked="moving?.kind === 'folder' ? subtree(moving.folder.id) : undefined"
				:busy="moveBusy"
				:create-in="moving?.kind === 'folder' ? undefined : folderId"
				@select="moveTo"
				@create="moveToNew"
			/>

			<AppConfirmDialog
				v-model:open="bulkTrashOpen"
				:title="t((info?.trashRetentionDays ?? 0) > 0 ? 'bulk.trashTitle' : 'bulk.deleteTitle', { n: selection.size.value }, selection.size.value)"
				:confirm-label="(info?.trashRetentionDays ?? 0) > 0 ? t('fileDetail.moveToTrash') : t('bulk.deleteForGood')"
				:busy="bulkBusy"
				confirm-testid="bulk-trash-confirm"
				@confirm="bulkTrash"
			>
				<div class="text-sm space-y-2">
					<p>
						{{ (info?.trashRetentionDays ?? 0) > 0
							? t('bulk.trashBody', { days: info?.trashRetentionDays }, info?.trashRetentionDays ?? 0)
							: t('bulk.deleteBody', { n: selection.size.value }, selection.size.value) }}
					</p>
					<p v-if="bulkShares">
						{{ t((info?.trashRetentionDays ?? 0) > 0 ? 'bulk.trashLinks' : 'bulk.deleteLinks', { n: bulkShares }, bulkShares) }}
					</p>
				</div>
			</AppConfirmDialog>

			<AppConfirmDialog
				v-model:open="sendTo.replaceOpen.value"
				:title="t('automations.send.replace.title', { n: sendTo.replacing.value?.fileIds.length ?? 0, name: sendTo.replacing.value?.workflow.name }, sendTo.replacing.value?.fileIds.length ?? 0)"
				:confirm-label="t('automations.send.replace.confirm')"
				color="primary"
				:busy="sendTo.replaceBusy.value"
				confirm-testid="send-replace-confirm"
				@confirm="sendTo.confirmReplace"
			>
				<div class="text-sm space-y-2">
					<p>{{ t('automations.send.replace.body', { name: sendTo.replacing.value?.workflow.name }) }}</p>
					<p>
						{{ (info?.trashRetentionDays ?? 0) > 0
							? t('automations.send.replace.trash', { days: info?.trashRetentionDays }, info?.trashRetentionDays ?? 0)
							: t('automations.send.replace.delete') }}
					</p>
					<p>{{ t('automations.send.replace.data') }}</p>
					<p>{{ t('automations.send.replace.kept') }}</p>
				</div>
			</AppConfirmDialog>

			<FilesFilePreview v-if="previewId" :id="previewId" :items="previewItems" @navigate="openPreview" @close="closePreview" @details="previewDetails" />

			<AppConfirmDialog
				v-model:open="trashFolderOpen"
				:title="t((info?.trashRetentionDays ?? 0) > 0 ? 'folders.trashTitle' : 'folders.deleteTitle')"
				:confirm-label="(info?.trashRetentionDays ?? 0) > 0 ? t('fileDetail.moveToTrash') : t('common.delete')"
				@confirm="folderActions.trash"
			>
				<div class="text-sm space-y-2">
					<i18n-t :keypath="(info?.trashRetentionDays ?? 0) > 0 ? 'folders.trashBody' : 'folders.deleteBody'" tag="p" :plural="info?.trashRetentionDays ?? 0">
						<template #name>
							<strong class="break-all">{{ trashingFolder?.name }}</strong>
						</template>
						<template #days>
							{{ info?.trashRetentionDays }}
						</template>
					</i18n-t>
					<p>{{ t('folders.linksOff') }}</p>
				</div>
			</AppConfirmDialog>
		</template>
	</UDashboardPanel>

	<UDashboardPanel
		v-if="wide && inspectorOpen && (selectedId || multi)"
		id="inspector"
		:default-size="22.5"
		:min-size="20"
		:max-size="30"
		resizable
		:ui="{ body: 'p-0 sm:p-0 gap-0 sm:gap-0' }"
	>
		<template #body>
			<FilesSelectionSummary v-if="multi" :files="selectedFiles" :count="selection.size.value" @close="inspectorOpen = false" @remove="selection.toggle($event)" />
			<FileDetail v-else-if="selectedId" :id="selectedId" :automation="selectedFiles[0]?.automation" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="inspectorOpen = false" @preview="openPreview(selectedId)" />
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'
import { useInfiniteScroll } from '@vueuse/core'
import * as Api from '~/api/generated'

const router = useRouter()
const toast = useToast()
const notifyError = useErrorToast()
const { t } = useI18n()
const me = useState<Me | null>('me')

const workspace = ref<HTMLElement>()
const { view, wide, treeWide, treeOpen, explorerOpen, explorerWidth, explorerMin, explorerMax, toggleExplorer, resizeExplorer, startResize, onResizeKey, gutter } = useFilesLayout(workspace)

const { refresh: refreshFolders, children, path, subtree, byId } = useFolders()
const { loaded: tagsLoaded, byId: tagsById, refresh: refreshTags } = useTags()
const { loaded: fieldsLoaded, refresh: refreshFields } = useFields()

const filters = useFileFilters({ tags: { loaded: tagsLoaded, byId: tagsById } })
const { folderId, searching, filtered, recursive, includeSubfolders, includeSubfoldersFilter, sort, sortOptions, search, parsed, filterParts, problemText, chipLabel, removePart, clearFilters, setFilters } = filters
const currentFolder = computed(() => folderId.value ? byId.value.get(folderId.value) ?? null : null)
const breadcrumb = computed(() => [
	{ label: t('files.title'), icon: 'i-lucide-files', to: { path: '/' } },
	...path(folderId.value).map(f => ({ label: f.name, to: { path: '/', query: { folder: f.id } } })),
])

const builder = ref<{ reset: () => void }>()
const builderOpen = ref(false)
watch(builderOpen, async (open) => {
	if (!open) return
	await Promise.all([
		fieldsLoaded.value ? null : refreshFields().catch(() => {}),
		tagsLoaded.value ? null : refreshTags().catch(() => {}),
		parsed.value.q === search.value.trim() ? null : filters.parse(search.value.trim()),
	])
	await nextTick()
	builder.value?.reset()
})

const list = useFileList({
	query: () => filters.query.value,
	sort: () => sort.value,
	atTop: () => (workspace.value?.scrollTop ?? 0) < 80,
	onLeave: id => selected.forget(id),
})
const { files, total, nextCursor, loading, loadingMore, error, incoming, load, loadMore } = list
useInfiniteScroll(workspace, loadMore, {
	distance: 800,
	canLoadMore: () => !!nextCursor.value && !error.value && !loading.value && !loadingMore.value,
})

const invalidSearch = computed(() => {
	const data = (error.value as { data?: Problem } | null)?.data
	if (data?.code !== 'search_invalid') return []
	return ((data.args?.problems ?? []) as SearchProblem[]).map(problemText)
})

const selected = useFileSelectionState({
	files: () => files.value,
	hasMore: () => !!nextCursor.value,
	lookup: ids => list.lookup(ids),
	generation: list.generation,
})
const { selection, selectedId, selectedFiles, multi, checkMode, inspectorOpen, previewId, previewItems, openPreview, closePreview, previewDetails } = selected
const automation = useFileAutomation(() => files.value, list.reconcile)
useFallbackPoll(() => refreshFolders().catch(() => {}), 60_000)

async function showNewFiles() {
	await list.showIncoming()
	workspace.value?.scrollTo({ top: 0, behavior: 'smooth' })
}
watch([folderId, filters.matchKey, sort], async ([folder, filters], [previousFolder, previousFilters]) => {
	if (folder !== previousFolder) selected.reset()
	await load()
	if (folder === previousFolder && filters !== previousFilters) selected.prune()
})
await Promise.all([refreshFolders().catch(() => {}), refreshTags().catch(() => {})])
await load()

const subfolders = computed(() => filtered.value ? [] : children(folderId.value))

function location(f: FileItem): FileLocation | null {
	if (f.folderId === folderId.value) return null
	const full = path(f.folderId)
	const relative = full.slice(folderId.value ? path(folderId.value).length : 0)
	if (!relative.length) return null
	return { label: relative.map(x => x.name).join(' / '), full: [t('files.title'), ...full.map(x => x.name)].join(' / ') }
}
const locations = computed(() => new Map(files.value.map(f => [f.id, location(f)])))
const showLocation = computed(() => [...locations.value.values()].some(Boolean))

const countLine = computed(() => {
	if (filtered.value) {
		if (!total.value) return ''
		const matches = searching.value ? t('files.matching', { n: total.value }, total.value) : t('files.count', { n: total.value }, total.value)
		return recursive.value ? `${matches} · ${t('files.includingSubfolders')}` : matches
	}
	return [
		subfolders.value.length ? t('folders.count', { n: subfolders.value.length }, subfolders.value.length) : null,
		total.value !== null ? t('files.count', { n: total.value }, total.value) : null,
	].filter(Boolean).join(' · ')
})

const uploads = useUploads(() => {
	load()
	refreshFolders().catch(() => {})
})
const processing = computed(() => filtered.value
	? []
	: uploads.jobs.value.filter(j => (j.status === 'queued' || j.status === 'uploading') && uploads.folderOf(j.id) === folderId.value))
const picker = ref<HTMLInputElement>()

function onPick(event: Event) {
	const input = event.target as HTMLInputElement
	if (input.files) uploads.add(Array.from(input.files), folderId.value)
	input.value = ''
}

const dragging = ref(false)
let dragDepth = 0
const hasFiles = (e: DragEvent) => e.dataTransfer?.types.includes('Files') ?? false

function onDragEnter(e: DragEvent) {
	if (!hasFiles(e)) return
	dragDepth++
	dragging.value = true
}
function onDragLeave(e: DragEvent) {
	if (!hasFiles(e)) return
	dragDepth = Math.max(0, dragDepth - 1)
	if (dragDepth === 0) dragging.value = false
}
function onDrop(e: DragEvent) {
	dragDepth = 0
	dragging.value = false
	if (e.dataTransfer?.files.length) uploads.add(Array.from(e.dataTransfer.files), folderId.value)
}

function onPaste(e: ClipboardEvent) {
	const target = e.target as HTMLElement | null
	if (target?.closest('input, textarea, [contenteditable="true"]')) return
	if (e.clipboardData?.files.length) {
		uploads.add(Array.from(e.clipboardData.files), folderId.value)
		return
	}
	const text = e.clipboardData?.getData('text/plain')
	if (text?.trim() && !target?.closest('[role="dialog"]')) {
		e.preventDefault()
		openPaste(text)
	}
}

const pasteOpen = ref(false)
const pasteText = ref('')
function openPaste(text = '') {
	pasteText.value = text
	pasteOpen.value = true
}
onMounted(() => {
	window.addEventListener('paste', onPaste)
	const shared = takeSharedUploads()
	if (shared.length) uploads.add(shared, folderId.value)
})
onBeforeUnmount(() => window.removeEventListener('paste', onPaste))

const detailOpen = computed({
	get: () => !wide.value && !!selectedId.value && !checkMode.value && inspectorOpen.value,
	set: (v) => { inspectorOpen.value = v },
})

function onChanged(detail: FileDetail) {
	list.patch(detail)
}

function onMoved(detail: FileDetail) {
	onChanged(detail)
	refreshFolders().catch(() => {})
}

function onDeleted(file: FileDetail, trashed: boolean) {
	list.remove(file.id)
	selectedId.value = null
	refreshFolders().catch(() => {})
	toast.add({
		title: t(trashed ? 'files.trashed' : 'files.deleted'),
		description: file.name,
		color: 'success',
		icon: 'i-lucide-check',
		actions: trashed ? [{ label: t('files.undo'), color: 'neutral', variant: 'outline', onClick: () => { restore(file.id) } }] : undefined,
	})
}

async function restore(id: string) {
	try {
		await Api.restoreTrashItem({ path: { id } })
		toast.add({ title: t('trash.restored'), description: t('trash.restoredHelp'), color: 'success', icon: 'i-lucide-check' })
		await load()
	}
	catch (e) {
		notifyError(t('files.restoreError'), e)
	}
}

const { data: info } = useAsyncData('instance', () => Api.getInstance().then(r => r.data))

async function afterBulk() {
	await Promise.all([load(), refreshFolders().catch(() => {}), refreshTags().catch(() => {})])
	await selected.prune()
}

const archive = useArchiveDownload()
const shareTarget = ref<ShareTarget | null>(null)
const shareOpen = computed({
	get: () => !!shareTarget.value,
	set: (v) => { if (!v) shareTarget.value = null },
})

function shareSelection() {
	const ids = [...selection.ids.value]
	const single = ids.length === 1 ? selectedFiles.value.find(f => f.id === ids[0]) : undefined
	shareTarget.value = ids.length === 1
		? { kind: 'file', id: ids[0]!, name: single?.name ?? '', mimeType: single?.mimeType }
		: { kind: 'files', ids }
}

function downloadSelection() {
	return archive.download({ fileIds: [...selection.ids.value] })
}

const folderActions = useFolderActions({
	folderId,
	load,
	fileMoved: onMoved,
	afterBulk,
	trashRetained: () => (info.value?.trashRetentionDays ?? 0) > 0,
	share: (folder) => { shareTarget.value = { kind: 'folder', id: folder.id, name: folder.name } },
	download: folder => archive.download({ folderIds: [folder.id] }),
})
const { nameDialog, nameDialogOpen, nameError, nameBusy, newFolder, submitName, moving, moveOpen, moveBusy, moveTo, moveToNew, trashing: trashingFolder, trashOpen: trashFolderOpen, folderMenu } = folderActions

const bulk = useBulkActions({
	selection,
	selectedFiles,
	afterBulk,
})
const sendTo = useSendToWorkflow(ids => automation.markRunning(ids))
const { busy: bulkBusy, commonFolder, tagSearch, tagMenuOpen, tagGroups, shares: bulkShares, trashOpen: bulkTrashOpen, trash: bulkTrash } = bulk

const fileGrid = ref<FileItemsView>()
const fileTable = ref<FileItemsView>()
const { onItemClick, onDoubleClick, onCheck, checkShift } = useFileGridKeys({
	workspace,
	items: () => view.value === 'grid' ? fileGrid.value : fileTable.value,
	selection,
	checkMode,
	inspectorOpen,
	previewOpen: () => !!previewId.value,
	openPreview,
	confirmTrash: () => { bulkTrashOpen.value = true },
})

function onCheckClick(id: string, shift: boolean) {
	checkShift.value = shift
	onCheck(id)
}

function dragFiles(e: DragEvent, f: FileItem) {
	drag.startFile(e, selection.has(f.id) && multi.value ? selectedFiles.value : [f])
}

function bulkMove() {
	folderActions.openMove({ kind: 'files', ids: [...selection.ids.value] })
}

function openContainingFolder(f: FileItem) {
	router.push(fileLocation(f))
}

const transcribe = useTranscribeDialog()

/** A Transcribe item for the audio and video files among the given ones, or nothing when there are none. */
function transcribeItem(items: FileItem[]): ContextMenuItem[] {
	const ids = items.filter(f => isTranscribable(f.mimeType)).map(f => f.id)
	if (!ids.length) return []
	const label = items.length === 1 ? t('transcription.menu.transcribe') : t('transcription.menu.transcribeMany', { n: ids.length }, ids.length)
	return [{ label, icon: 'i-lucide-audio-lines', onSelect: () => transcribe.openFor(ids) }]
}

function fileMenu(f: FileItem): ContextMenuItem[][] {
	if (multi.value && selection.has(f.id)) {
		const n = selection.size.value
		return [[
			{ label: t('bulk.moveFiles', { n }, n), icon: 'i-lucide-folder-input', onSelect: bulkMove },
			sendTo.menuItem(() => [...selection.ids.value]),
			...transcribeItem(selectedFiles.value),
		], [
			{ label: t('sharing.shareFiles', { n }, n), icon: 'i-lucide-link', onSelect: shareSelection },
			{ label: t('bulk.downloadFiles', { n }, n), icon: 'i-lucide-download', onSelect: downloadSelection },
		], [
			{ label: t('bulk.trashFiles', { n }, n), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { bulkTrashOpen.value = true } },
		]]
	}
	return [[
		{ label: t('preview.open'), icon: 'i-lucide-eye', onSelect: () => openPreview(f.id) },
		...(f.folderId !== folderId.value ? [{ label: t('files.openFolder'), icon: 'i-lucide-folder-open', onSelect: () => openContainingFolder(f) }] : []),
		{ label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => folderActions.openMove({ kind: 'file', file: f }) },
		sendTo.menuItem(() => [f.id]),
		...transcribeItem([f]),
		...(f.automation?.runId ? [{ label: t('files.automation.viewRun'), icon: 'i-lucide-workflow', to: `/automations/runs/${f.automation.runId}` }] : []),
	]]
}

const drag = useDragMove()
const dropTarget = ref<string | null>(null)
watch(drag.movedFile, (detail) => { if (detail) onMoved(detail) })
watch(drag.movedMany, () => { afterBulk() })
watch(drag.failed, () => { load() })

function onFolderDragOver(e: DragEvent, id: string | null) {
	if (drag.over(e, id)) dropTarget.value = id ?? 'root'
}

function onFolderDrop(e: DragEvent, id: string | null) {
	dropTarget.value = null
	drag.drop(e, id)
}

const bulkMenu = computed(() => [[
	{ label: t('bulk.selectLoaded', { n: files.value.length }, files.value.length), icon: 'i-lucide-check-check', onSelect: () => selection.selectAll() },
	{ label: t('bulk.clear'), icon: 'i-lucide-x', kbds: ['escape'], onSelect: () => selection.clear() },
], [
	{ label: t('files.upload'), icon: 'i-lucide-upload', onSelect: () => picker.value?.click() },
	{ label: t('folders.new'), icon: 'i-lucide-folder-plus', onSelect: () => newFolder(folderId.value) },
	{ label: t('files.newPaste'), icon: 'i-lucide-file-code', onSelect: () => openPaste() },
	{ label: t('move.toNew'), icon: 'i-lucide-folder-input', onSelect: () => folderActions.moveToNewFolder([...selection.ids.value]) },
	sendTo.menuItem(() => [...selection.ids.value]),
	...transcribeItem(selectedFiles.value),
], [
	{ label: t('bulk.trashFiles', { n: selection.size.value }, selection.size.value), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { bulkTrashOpen.value = true } },
]])
</script>
