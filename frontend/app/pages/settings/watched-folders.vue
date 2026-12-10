<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('watchedFolders.title')" :description="t('watchedFolders.intro')" docs="/self-hosting/watched-folders">
			<UButton icon="i-lucide-plus" :disabled="!list || list.roots.length === 0" data-testid="new-watched-folder" @click="openForm(null)">
				{{ t('watchedFolders.add') }}
			</UButton>
		</AppSectionHeader>

		<UAlert v-if="loadError" color="error" variant="subtle" :title="t('watchedFolders.loadError')" :description="problemMessage(loadError)" />
		<UAlert v-else-if="list && list.roots.length === 0" color="neutral" variant="subtle" icon="i-lucide-info" :title="t('watchedFolders.noRootsTitle')" :description="t('watchedFolders.noRoots')" :actions="[{ label: t('docs.addFolder'), trailingIcon: 'i-lucide-arrow-up-right', color: 'neutral', variant: 'outline', to: docs('/self-hosting/watched-folders#make-a-folder-available'), target: '_blank' }]" data-testid="watched-no-roots" />

		<template v-if="list && !loadError">
			<UEmpty v-if="list.items.length === 0 && list.roots.length > 0" icon="i-lucide-folder-sync" :title="t('watchedFolders.emptyTitle')" :description="t('watchedFolders.emptyDescription')" />
			<ul v-else-if="list.items.length > 0" class="divide-y divide-default border border-default rounded-md" data-testid="watched-folders">
				<li v-for="folder in list.items" :key="folder.id" class="flex items-start gap-3 px-3 py-2.5">
					<UIcon name="i-lucide-folder-sync" class="size-4 mt-0.5 shrink-0 text-muted" />
					<div class="min-w-0 flex-1 space-y-0.5">
						<div class="flex flex-wrap items-center gap-x-2 gap-y-1">
							<span class="font-medium text-highlighted truncate">{{ folder.name }}</span>
							<UBadge v-if="!folder.enabled" color="neutral" variant="subtle" size="sm">
								{{ t('watchedFolders.paused') }}
							</UBadge>
							<UBadge v-else-if="folder.error" color="error" variant="subtle" size="sm">
								{{ t('watchedFolders.needsAttention') }}
							</UBadge>
							<UButton v-if="folder.failedCount > 0" color="warning" variant="link" size="xs" class="p-0" @click="openProblems(folder)">
								{{ t('watchedFolders.problemCount', { n: folder.failedCount }, folder.failedCount) }}
							</UButton>
						</div>
						<p class="text-meta text-muted font-mono truncate">
							{{ serverPath(folder) }}
						</p>
						<p class="text-meta text-muted">
							{{ destination(folder) }} · {{ t(`watchedFolders.after.${folder.afterImport}.short`) }}
						</p>
						<p class="text-meta text-muted tabular-nums">
							{{ t('watchedFolders.imported', { n: folder.importedCount }, folder.importedCount) }}<template v-if="folder.skippedCount > 0">
								· {{ t('watchedFolders.skipped', { n: folder.skippedCount }, folder.skippedCount) }}
							</template>
							· {{ folder.lastCheckedAt ? t('watchedFolders.lastChecked', { when: formatRelative(folder.lastCheckedAt) }) : t('watchedFolders.notCheckedYet') }}
						</p>
						<p v-if="folder.error" class="text-meta text-error">
							{{ folder.error }}
						</p>
					</div>
					<UDropdownMenu :items="menu(folder)" :content="{ align: 'end' }">
						<AppIconButton icon="i-lucide-ellipsis" size="sm" :label="t('watchedFolders.actionsFor', { name: folder.name })" />
					</UDropdownMenu>
				</li>
			</ul>
			<p v-if="list.roots.length > 0" class="text-meta text-muted">
				{{ t('watchedFolders.timing', { interval: list.checkIntervalSeconds, settle: list.settleSeconds }) }}
			</p>
		</template>

		<UModal v-model:open="formOpen" :title="editing ? t('watchedFolders.editTitle') : t('watchedFolders.addTitle')" :ui="{ content: 'max-w-xl' }">
			<template #body>
				<form id="watched-folder-form" class="space-y-4" @submit.prevent="save">
					<div class="grid gap-3 sm:grid-cols-[minmax(0,1fr)_minmax(0,1.4fr)]">
						<UFormField :label="t('watchedFolders.fields.root')" name="root">
							<USelect v-model="form.root" :items="rootItems" class="w-full" />
						</UFormField>
						<UFormField :label="t('watchedFolders.fields.path')" :help="t('watchedFolders.fields.pathHelp')" name="path">
							<UInput v-model="form.path" :placeholder="t('watchedFolders.fields.pathPlaceholder')" class="w-full font-mono" autocomplete="off" spellcheck="false" data-testid="watched-path" />
						</UFormField>
					</div>
					<UFormField :label="t('watchedFolders.fields.name')" :help="t('watchedFolders.fields.nameHelp')" name="name">
						<UInput v-model="form.name" maxlength="100" class="w-full" autocomplete="off" />
					</UFormField>
					<div class="grid gap-3 sm:grid-cols-2">
						<UFormField :label="t('watchedFolders.fields.owner')" name="owner">
							<USelect v-model="form.ownerId" :items="userItems" class="w-full" />
						</UFormField>
						<UFormField :label="t('watchedFolders.fields.target')" :help="t('watchedFolders.fields.targetHelp')" name="target">
							<UInput v-model="form.targetFolderName" :placeholder="t('watchedFolders.fields.targetPlaceholder')" class="w-full" autocomplete="off" data-testid="watched-target" />
						</UFormField>
					</div>
					<USwitch v-model="form.keepSubfolders" :label="t('watchedFolders.fields.keepSubfolders')" :description="t('watchedFolders.fields.keepSubfoldersHelp')" />
					<UFormField :label="t('watchedFolders.fields.afterImport')" name="afterImport">
						<URadioGroup v-model="form.afterImport" :items="afterItems" />
					</UFormField>
					<USwitch v-model="form.skipDuplicates" :label="t('watchedFolders.fields.skipDuplicates')" :description="t('watchedFolders.fields.skipDuplicatesHelp')" />
					<UFormField :label="t('watchedFolders.fields.intake')" name="intake">
						<URadioGroup v-model="form.intakeMode" :items="intakeItems" />
					</UFormField>
					<USwitch v-model="form.enabled" :label="t('watchedFolders.fields.enabled')" />
					<UAlert v-if="formError" color="error" variant="subtle" :title="formError" />
				</form>
			</template>
			<template #footer>
				<div class="flex w-full justify-end gap-2">
					<UButton color="neutral" variant="ghost" @click="formOpen = false">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" form="watched-folder-form" :loading="busy" :disabled="!form.root || !form.ownerId" data-testid="watched-save">
						{{ editing ? t('common.save') : t('watchedFolders.add') }}
					</UButton>
				</div>
			</template>
		</UModal>

		<UModal v-model:open="problemsOpen" :title="problemsFor ? t('watchedFolders.problemsTitle', { name: problemsFor.name }) : ''" :ui="{ content: 'max-w-2xl' }">
			<template #body>
				<p class="text-muted mb-3">
					{{ t('watchedFolders.problemsHelp') }}
				</p>
				<ul class="divide-y divide-default border border-default rounded-md" data-testid="watched-problems">
					<li v-for="problem in problems" :key="problem.id" class="px-3 py-2 space-y-0.5">
						<p class="font-mono text-sm text-highlighted break-all">
							{{ problem.path }}
						</p>
						<p class="text-meta text-muted">
							{{ reasonText(problem) }} · {{ formatBytes(problem.size) }} · {{ formatRelative(problem.at) }}
						</p>
						<p v-if="problem.error && problem.error !== reasonText(problem)" class="text-meta text-muted font-mono break-all">
							{{ problem.error }}
						</p>
					</li>
				</ul>
			</template>
			<template #footer>
				<div class="flex w-full justify-end gap-2">
					<UButton color="neutral" variant="ghost" @click="problemsOpen = false">
						{{ t('common.close') }}
					</UButton>
					<UButton icon="i-lucide-rotate-ccw" :loading="busy" @click="retry">
						{{ t('watchedFolders.retry') }}
					</UButton>
				</div>
			</template>
		</UModal>

		<AppConfirmDialog
			v-model:open="deleteOpen"
			:title="t('watchedFolders.deleteTitle', { name: deleting?.name ?? '' })"
			:description="t('watchedFolders.deleteHelp')"
			:confirm-label="t('watchedFolders.deleteConfirm')"
			:busy="busy"
			@confirm="remove"
		/>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ admin: true })

type WatchedFolder = Api.WatchedFolderItem
type Problem = Api.WatchedFolderProblem
type Form = { [K in keyof Api.WatchedFolderRequest]-?: NonNullable<Api.WatchedFolderRequest[K]> }

const { t, te } = useI18n()
const docs = useDocs()
const toast = useToast()
const showError = useErrorToast()
const me = useState<Me | null>('me')

const list = ref<Api.WatchedFolderList | null>(null)
const users = ref<UserAccount[]>([])
const loadError = ref<unknown>(null)

async function load() {
	try {
		list.value = (await Api.listWatchedFolders()).data
		loadError.value = null
	}
	catch (e) {
		loadError.value = e
	}
}
await Promise.all([load(), Api.listUsers().then(r => users.value = r.data.items.filter(u => u.status === 'active')).catch(() => {})])
useVisiblePoll(load, 15_000)

const rootItems = computed(() => (list.value?.roots ?? []).map(r => ({ label: r, value: r })))
const userItems = computed(() => users.value.map(u => ({ label: u.userName, value: u.id })))
const afterItems = computed(() => (['delete', 'move', 'keep'] as const).map(value => ({
	value,
	label: t(`watchedFolders.after.${value}.label`),
	description: t(`watchedFolders.after.${value}.description`),
})))
const intakeItems = computed(() => (['automatic', 'bypass'] as const).map(value => ({
	value,
	label: t(`watchedFolders.intake.${value}.label`),
	description: t(`watchedFolders.intake.${value}.description`),
})))

const serverPath = (folder: WatchedFolder) => folder.path ? `${folder.root.replace(/\/$/, '')}/${folder.path}` : folder.root
const destination = (folder: WatchedFolder) => folder.targetFolderName
	? t('watchedFolders.intoFolder', { user: folder.ownerName ?? '', folder: folder.targetFolderName })
	: t('watchedFolders.into', { user: folder.ownerName ?? '' })

function blank(): Form {
	return {
		root: list.value?.roots[0] ?? '',
		path: '',
		name: '',
		ownerId: me.value?.id ?? '',
		targetFolderName: '',
		keepSubfolders: true,
		afterImport: 'delete',
		skipDuplicates: true,
		intakeMode: 'automatic',
		enabled: true,
	}
}

const form = ref<Form>(blank())
const editing = ref<WatchedFolder | null>(null)
const formOpen = ref(false)
const formError = ref<string | null>(null)
const busy = ref(false)

function requestFrom(folder: WatchedFolder): Form {
	return {
		root: folder.root,
		path: folder.path,
		name: folder.name,
		ownerId: folder.ownerId,
		targetFolderName: folder.targetFolderName ?? '',
		keepSubfolders: folder.keepSubfolders,
		afterImport: folder.afterImport,
		skipDuplicates: folder.skipDuplicates,
		intakeMode: folder.intakeMode,
		enabled: folder.enabled,
	}
}

function openForm(folder: WatchedFolder | null) {
	editing.value = folder
	formError.value = null
	form.value = folder
		? requestFrom(folder)
		: blank()
	formOpen.value = true
}

async function save() {
	busy.value = true
	formError.value = null
	const body = { ...form.value, name: form.value.name.trim() || null, targetFolderName: form.value.targetFolderName.trim() || null }
	try {
		if (editing.value) {
			await Api.updateWatchedFolder({ path: { id: editing.value.id }, body })
		}
		else {
			await Api.createWatchedFolder({ body })
		}
		formOpen.value = false
		toast.add({ title: editing.value ? t('watchedFolders.saved') : t('watchedFolders.added'), color: 'success', icon: 'i-lucide-check' })
		await load()
	}
	catch (e) {
		formError.value = problemMessage(e)
	}
	finally {
		busy.value = false
	}
}

async function checkNow(folder: WatchedFolder) {
	try {
		await Api.checkWatchedFolder({ path: { id: folder.id } })
		toast.add({ title: t('watchedFolders.checking', { name: folder.name }), color: 'success', icon: 'i-lucide-check' })
		setTimeout(load, 2000)
	}
	catch (e) {
		showError(t('watchedFolders.checkFailed'), e)
	}
}

async function toggle(folder: WatchedFolder) {
	try {
		await Api.updateWatchedFolder({
			path: { id: folder.id },
			body: { ...requestFrom(folder), targetFolderName: folder.targetFolderName, enabled: !folder.enabled },
		})
		await load()
	}
	catch (e) {
		showError(t('watchedFolders.saveFailed'), e)
	}
}

const problemsFor = ref<WatchedFolder | null>(null)
const problems = ref<Problem[]>([])
const problemsOpen = computed({
	get: () => !!problemsFor.value,
	set: (v) => { if (!v) problemsFor.value = null },
})

async function openProblems(folder: WatchedFolder) {
	try {
		problems.value = (await Api.listWatchedFolderProblems({ path: { id: folder.id } })).data
		problemsFor.value = folder
	}
	catch (e) {
		showError(t('watchedFolders.loadError'), e)
	}
}

const reasonText = (problem: Problem) => problem.reason && te(`watchedFolders.reasons.${problem.reason}`)
	? t(`watchedFolders.reasons.${problem.reason}`)
	: problem.error ?? t('errors.generic')

async function retry() {
	const folder = problemsFor.value
	if (!folder) return
	busy.value = true
	try {
		await Api.retryWatchedFolder({ path: { id: folder.id } })
		problemsFor.value = null
		toast.add({ title: t('watchedFolders.retrying'), color: 'success', icon: 'i-lucide-check' })
		setTimeout(load, 2000)
	}
	catch (e) {
		showError(t('watchedFolders.checkFailed'), e)
	}
	finally {
		busy.value = false
	}
}

const deleting = ref<WatchedFolder | null>(null)
const deleteOpen = computed({
	get: () => !!deleting.value,
	set: (v) => { if (!v) deleting.value = null },
})

async function remove() {
	const folder = deleting.value
	if (!folder) return
	busy.value = true
	try {
		await Api.deleteWatchedFolder({ path: { id: folder.id } })
		deleting.value = null
		await load()
	}
	catch (e) {
		showError(t('watchedFolders.deleteFailed'), e)
	}
	finally {
		busy.value = false
	}
}

function menu(folder: WatchedFolder) {
	return [[
		{ label: t('watchedFolders.checkNow'), icon: 'i-lucide-refresh-cw', disabled: !folder.enabled, onSelect: () => checkNow(folder) },
		{ label: t('common.edit'), icon: 'i-lucide-pencil', onSelect: () => openForm(folder) },
		{ label: folder.enabled ? t('watchedFolders.pause') : t('watchedFolders.resume'), icon: folder.enabled ? 'i-lucide-pause' : 'i-lucide-play', onSelect: () => toggle(folder) },
		...(folder.failedCount > 0 ? [{ label: t('watchedFolders.showProblems'), icon: 'i-lucide-circle-alert', onSelect: () => openProblems(folder) }] : []),
	], [
		{ label: t('watchedFolders.stopWatching'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => deleting.value = folder },
	]]
}
</script>
