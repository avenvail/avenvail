import * as Api from '~/api/generated'

export type MoveTarget = { kind: 'folder', folder: Folder } | { kind: 'file', file: FileItem } | { kind: 'files', ids: string[] }
type NameDialog = { mode: 'create', parentId: string | null, moveIds?: string[] } | { mode: 'rename', folder: Folder }

interface FolderActionsOptions {
	folderId: Readonly<Ref<string | null>>
	/** Reloads the file list. */
	load: () => Promise<void>
	/** Applies one moved file to the list. */
	fileMoved: (detail: FileDetail) => void
	/** Refreshes everything a change to many files can touch. */
	afterBulk: () => Promise<void>
	/** Whether deleted items go to the trash. */
	trashRetained: () => boolean
	/** Opens the share dialog for a folder link. */
	share: (folder: Folder) => void
	/** Downloads the folder with everything in it as a ZIP. */
	download: (folder: Folder) => void
}

/** Creating, renaming, moving and trashing folders, and the move dialog for files and folders. */
export function useFolderActions(o: FolderActionsOptions) {
	const router = useRouter()
	const toast = useToast()
	const notifyError = useErrorToast()
	const { t } = useI18n()
	const { refresh: refreshFolders, create: createFolder, subtree, byId } = useFolders()

	function folderName(id: string | null) {
		return id ? byId.value.get(id)?.name ?? t('files.title') : t('files.title')
	}

	const bulk = useBulkRun()
	const nameDialog = ref<NameDialog | null>(null)
	const nameDialogOpen = computed({
		get: () => !!nameDialog.value,
		set: (v) => { if (!v) nameDialog.value = null },
	})
	const nameError = ref<string | null>(null)
	const nameBusy = ref(false)
	watch(nameDialog, () => { nameError.value = null })

	function newFolder(parentId: string | null) {
		nameDialog.value = { mode: 'create', parentId }
	}

	function moveToNewFolder(ids: string[]) {
		nameDialog.value = { mode: 'create', parentId: o.folderId.value, moveIds: ids }
	}

	async function submitName(name: string) {
		const dialog = nameDialog.value
		if (!dialog || (dialog.mode === 'create' && dialog.moveIds && bulk.blocked())) return
		nameBusy.value = true
		nameError.value = null
		try {
			if (dialog.mode === 'create' && dialog.moveIds) {
				const folder = await createFolder(name, dialog.parentId)
				nameDialog.value = null
				await moveFilesTo(dialog.moveIds, folder.id).catch(async (e) => {
					notifyError(t('move.error'), e)
					await o.load()
				})
				return
			}
			if (dialog.mode === 'create') {
				await createFolder(name, dialog.parentId)
				toast.add({ title: t('folders.created'), description: name.trim(), color: 'success', icon: 'i-lucide-check' })
			}
			else {
				await Api.renameFolder({ path: { id: dialog.folder.id }, body: { name, revision: dialog.folder.revision } })
				toast.add({ title: t('folders.renamed'), description: name.trim(), color: 'success', icon: 'i-lucide-check' })
			}
			nameDialog.value = null
			await refreshFolders()
		}
		catch (e) {
			nameError.value = problemMessage(e)
		}
		finally {
			nameBusy.value = false
		}
	}

	const moving = ref<MoveTarget | null>(null)
	const moveOpen = computed({
		get: () => !!moving.value,
		set: (v) => { if (!v) moving.value = null },
	})
	const moveBusy = ref(false)

	function openMove(target: MoveTarget) {
		moving.value = target
	}

	async function moveFile(file: Pick<FileItem, 'id' | 'name' | 'revision'>, destination: string | null) {
		const { data: detail } = await Api.moveFile({ path: { id: file.id }, body: { folderId: destination, revision: file.revision } })
		o.fileMoved(detail as FileDetail)
	}

	async function moveFilesTo(ids: string[], destination: string | null) {
		const result = await bulk.sendAll(ids, batch => Api.bulkFiles({ body: { action: 'move', ids: batch, folderId: destination } }))
		if (!result) return
		bulkToast(toast, t, result, t('move.moved', { name: folderName(destination) }), t('bulk.files', { n: result.succeeded }, result.succeeded))
		await o.afterBulk()
	}

	async function moveToNew(name: string) {
		if (moving.value?.kind === 'files' && bulk.blocked()) return
		moveBusy.value = true
		let folder: Folder
		try {
			folder = await createFolder(name, o.folderId.value)
		}
		catch (e) {
			notifyError(t('move.error'), e)
			moveBusy.value = false
			return
		}
		moveBusy.value = false
		await moveTo(folder.id)
	}

	async function moveTo(destination: string | null) {
		const target = moving.value
		if (!target) return
		moveBusy.value = true
		try {
			if (target.kind === 'files') {
				if (bulk.blocked()) return
				moving.value = null
				await moveFilesTo(target.ids, destination)
				return
			}
			if (target.kind === 'folder') {
				await Api.moveFolder({ path: { id: target.folder.id }, body: { folderId: destination, revision: target.folder.revision } })
				await refreshFolders()
			}
			else {
				await moveFile(target.file, destination)
			}
			toast.add({ title: t('move.moved', { name: folderName(destination) }), description: target.kind === 'folder' ? target.folder.name : target.file.name, color: 'success', icon: 'i-lucide-check' })
			moving.value = null
		}
		catch (e) {
			notifyError(t('move.error'), e)
			await Promise.all([o.load(), refreshFolders()])
		}
		finally {
			moveBusy.value = false
		}
	}

	const trashing = ref<Folder | null>(null)
	const trashOpen = computed({
		get: () => !!trashing.value,
		set: (v) => { if (!v) trashing.value = null },
	})

	async function trash() {
		const folder = trashing.value
		if (!folder) return
		const trashed = o.trashRetained()
		try {
			const inside = !!o.folderId.value && subtree(folder.id).has(o.folderId.value)
			await Api.trashFolder({ path: { id: folder.id } })
			trashing.value = null
			await refreshFolders()
			if (inside) await router.push({ path: '/', query: folder.parentId ? { folder: folder.parentId } : {} })
			else await o.load()
			toast.add({
				title: t(trashed ? 'folders.trashed' : 'folders.deleted'),
				description: folder.name,
				color: 'success',
				icon: 'i-lucide-check',
				actions: trashed ? [{ label: t('files.undo'), color: 'neutral', variant: 'outline', onClick: () => { restore(folder.id) } }] : undefined,
			})
		}
		catch (e) {
			notifyError(t('folders.deleteError'), e)
		}
	}

	async function restore(id: string) {
		try {
			await Api.restoreTrashItem({ path: { id } })
			await Promise.all([o.load(), refreshFolders()])
		}
		catch (e) {
			notifyError(t('files.restoreError'), e)
		}
	}

	function folderMenu(folder: Folder) {
		return [[
			{ label: t('folders.newSubfolder'), icon: 'i-lucide-folder-plus', onSelect: () => newFolder(folder.id) },
			{ label: t('folders.rename'), icon: 'i-lucide-pencil', onSelect: () => { nameDialog.value = { mode: 'rename', folder } } },
			{ label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => openMove({ kind: 'folder', folder }) },
		], [
			{ label: t('sharing.shareFolder'), icon: 'i-lucide-link', onSelect: () => o.share(folder) },
			{ label: t('archive.downloadFolder'), icon: 'i-lucide-download', onSelect: () => o.download(folder) },
		], [
			{ label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { trashing.value = folder } },
		]]
	}

	return {
		nameDialog: computed(() => nameDialog.value),
		nameDialogOpen,
		nameError: computed(() => nameError.value),
		nameBusy: computed(() => nameBusy.value),
		newFolder,
		moveToNewFolder,
		submitName,
		moving: computed(() => moving.value),
		moveOpen,
		moveBusy: computed(() => moveBusy.value),
		openMove,
		moveTo,
		moveToNew,
		trashing: computed(() => trashing.value),
		trashOpen,
		trash,
		folderMenu,
	}
}
