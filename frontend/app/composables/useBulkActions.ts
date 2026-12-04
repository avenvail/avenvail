import * as Api from '~/api/generated'

interface BulkActionsOptions {
	selection: Pick<ReturnType<typeof useFileSelection>, 'ids' | 'size' | 'replace'>
	/** The selected files that are loaded or known. */
	selectedFiles: Readonly<Ref<FileItem[]>>
	/** Refreshes everything a change to many files can touch. */
	afterBulk: () => Promise<void>
	markRunning: (ids: string[]) => void
}

/** Tagging, trashing and running workflows on the selected files. */
export function useBulkActions(o: BulkActionsOptions) {
	const toast = useToast()
	const { t } = useI18n()
	const { tags: allTags } = useTags()

	const busy = ref(false)
	async function run(body: Record<string, unknown>) {
		busy.value = true
		try {
			return (await Api.bulkFiles({ body: { ids: [...o.selection.ids.value], ...body } })).data
		}
		catch (e) {
			toast.add({ title: t('bulk.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
			await o.afterBulk()
			return null
		}
		finally {
			busy.value = false
		}
	}

	/** The folder every selected file is in, when they share one and all are known. */
	const commonFolder = computed(() => {
		const folders = new Set(o.selectedFiles.value.map(f => f.folderId))
		return folders.size === 1 && o.selectedFiles.value.length === o.selection.size.value ? [...folders][0]! : undefined
	})

	const tagSearch = ref('')
	const tagMenuOpen = ref(false)
	watch(tagMenuOpen, (v) => { if (v) tagSearch.value = '' })

	function tagState(id: string) {
		const known = o.selectedFiles.value
		const count = known.filter(f => f.tags.some(tag => tag.id === id)).length
		if (!count) return 'none'
		return count === known.length && known.length === o.selection.size.value ? 'all' : 'some'
	}

	async function tag(name: string) {
		const result = await run({ action: 'tag', tag: name })
		if (!result) return
		bulkToast(toast, t, result, t('bulk.tagged', { name: result.tag?.name ?? name }), t('bulk.files', { n: result.succeeded }, result.succeeded))
		await o.afterBulk()
	}

	async function untag(tag: Tag) {
		const result = await run({ action: 'untag', tagId: tag.id })
		if (!result) return
		bulkToast(toast, t, result, t('bulk.untagged', { name: tag.name }), t('bulk.files', { n: result.succeeded }, result.succeeded))
		await o.afterBulk()
	}

	const tagGroups = computed(() => {
		const term = tagSearch.value.trim()
		const exact = allTags.value.some(tag => tag.name.toLocaleLowerCase() === term.toLocaleLowerCase())
		const states = allTags.value.map(tag => ({ tag, state: tagState(tag.id) }))
		const pick = (action: () => void) => () => {
			tagMenuOpen.value = false
			action()
		}
		return [
			...(term && !exact
				? [{ id: 'create', ignoreFilter: true, items: [{ label: t('bulk.createTag', { name: term }), icon: 'i-lucide-plus', onSelect: pick(() => tag(term)) }] }]
				: []),
			{
				id: 'add',
				label: t('bulk.addTag'),
				items: states.filter(s => s.state !== 'all').map(({ tag: item, state }) => ({
					label: item.name,
					icon: 'i-lucide-plus',
					suffix: state === 'some' ? t('bulk.onSome') : undefined,
					onSelect: pick(() => tag(item.name)),
				})),
			},
			{
				id: 'remove',
				label: t('bulk.removeTag'),
				items: states.filter(s => s.state !== 'none').map(({ tag: item, state }) => ({
					label: item.name,
					icon: 'i-lucide-minus',
					suffix: state === 'all' ? t('bulk.onAll') : t('bulk.onSome'),
					onSelect: pick(() => untag(item)),
				})),
			},
		]
	})

	const shares = computed(() => o.selectedFiles.value.filter(f => f.shareUrl).length)
	const trashOpen = ref(false)

	async function trash() {
		const ids = [...o.selection.ids.value]
		const result = await run({ action: 'trash' })
		trashOpen.value = false
		if (!result) return
		const trashed = result.trashed !== false
		const restorable = result.items.filter(i => i.ok).map(i => i.id)
		bulkToast(
			toast, t, result,
			t(trashed ? 'bulk.trashed' : 'bulk.deleted', { n: result.succeeded }, result.succeeded),
			trashed ? t('bulk.trashedHelp') : '',
			trashed ? [{ label: t('files.undo'), onClick: () => { undoTrash(restorable) } }] : undefined,
		)
		o.selection.replace(ids.filter(id => !restorable.includes(id)))
		await o.afterBulk()
	}

	async function undoTrash(ids: string[]) {
		try {
			const { data: result } = await Api.bulkTrash({ body: { action: 'restore', ids } })
			bulkToast(toast, t, result, t('bulk.restored', { n: result.succeeded }, result.succeeded), t('trash.restoredHelp'))
			await o.afterBulk()
		}
		catch (e) {
			toast.add({ title: t('files.restoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	const manualWorkflows = ref<WorkflowItem[] | null>(null)
	watch(() => o.selection.size.value > 0, async (any) => {
		if (!any || manualWorkflows.value) return
		manualWorkflows.value = (await Api.listWorkflows().then(r => r.data, () => ({ items: [] }))).items
			.filter(w => w.enabled && w.triggerType?.startsWith('avenvail.core.manual@'))
	})

	async function runWorkflow(workflow: WorkflowItem) {
		try {
			const { data: result } = await Api.runWorkflow({ path: { id: workflow.id }, body: { fileIds: [...o.selection.ids.value] } })
			o.markRunning(result.runs.map(r => r.fileId))
			toast.add({
				title: t('automations.started', { n: result.runs.length, name: workflow.name }, result.runs.length),
				description: result.skipped.length ? t('automations.skipped', result.skipped.length) : undefined,
				color: 'success',
				icon: 'i-lucide-check',
				actions: [{ label: t('automations.viewRuns'), color: 'neutral', variant: 'outline', to: `/automations/${workflow.id}?tab=runs` }],
			})
		}
		catch (e) {
			toast.add({ title: t('automations.runError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	return {
		busy: computed(() => busy.value),
		commonFolder,
		tagSearch,
		tagMenuOpen,
		tagGroups,
		shares,
		trashOpen,
		trash,
		manualWorkflows: computed(() => manualWorkflows.value),
		runWorkflow,
	}
}
