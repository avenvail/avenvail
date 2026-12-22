import type { ContextMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

/** The most files one request can start a workflow on. */
const runBatchSize = 100

/** Active workflows that chosen files can be sent to, and starting them. */
export function useSendToWorkflow(markRunning: (ids: string[]) => void) {
	const toast = useToast()
	const notifyError = useErrorToast()
	const { t } = useI18n()
	const live = useLiveEvents()
	const bulk = useBulkRun()

	const workflows = ref<WorkflowItem[] | null>(null)
	let loading: Promise<void> | null = null

	function load() {
		loading ??= Api.listWorkflows({ query: { runsOnFiles: true } })
			.then(
				(r) => { workflows.value = r.data.items },
				() => { workflows.value ??= [] },
			)
			.finally(() => { loading = null })
		return loading
	}

	if (import.meta.client) load()
	live.on('workflows.changed', () => { load() })
	live.onResync(() => { load() })

	async function send(workflow: WorkflowItem, fileIds: string[]) {
		if (!fileIds.length) return
		let started = 0
		let skipped = 0
		let error: unknown
		const ran = await bulk.run(fileIds.length, runBatchSize, async (onProgress) => {
			for (const batch of batches(fileIds, runBatchSize)) {
				if (started + skipped) onProgress(started + skipped)
				try {
					const { data: result } = await Api.runWorkflow({ path: { id: workflow.id }, body: { fileIds: batch } })
					markRunning(result.runs.map(r => r.fileId))
					started += result.runs.length
					skipped += result.skipped.length
				}
				catch (e) {
					error = e
					break
				}
			}
			return true
		})
		if (!ran) return
		if (error) load()
		if (error && !started && !skipped) {
			notifyError(t('automations.runError'), error)
			return
		}
		const left = fileIds.length - started - skipped
		toast.add({
			title: t('automations.started', { n: started, name: workflow.name }, started),
			description: error
				? t('automations.stopped', { skipped, left, reason: problemMessage(error) })
				: skipped ? t('automations.skipped', skipped) : undefined,
			color: error ? 'warning' : 'success',
			icon: error ? 'i-lucide-triangle-alert' : 'i-lucide-check',
			actions: [{ label: t('automations.viewRuns'), color: 'neutral', variant: 'outline', to: `/automations/${workflow.id}?tab=runs` }],
		})
	}

	/** An intake workflow waiting for the person to confirm that it replaces the files. */
	const replacing = ref<{ workflow: WorkflowItem, fileIds: string[] } | null>(null)
	const busy = ref(false)

	async function confirmReplace() {
		if (!replacing.value) return
		busy.value = true
		try {
			await send(replacing.value.workflow, replacing.value.fileIds)
		}
		finally {
			busy.value = false
			replacing.value = null
		}
	}

	function choose(workflow: WorkflowItem, fileIds: string[]) {
		if (workflow.kind === 'intake') replacing.value = { workflow, fileIds }
		else send(workflow, fileIds)
	}

	/** A "Send to workflow" menu item for the given files, with one child per workflow. */
	function menuItem(fileIds: () => string[]): ContextMenuItem {
		const list = workflows.value
		const item = (w: WorkflowItem): ContextMenuItem => ({ label: w.name, onSelect: () => { choose(w, fileIds()) } })
		const library = list?.filter(w => w.kind !== 'intake') ?? []
		const intake = list?.filter(w => w.kind === 'intake') ?? []
		const children: ContextMenuItem[] = list === null
			? [{ label: t('automations.send.loading'), icon: 'i-lucide-loader-circle', disabled: true }]
			: list.length
				? [
						...library.map(item),
						...(intake.length ? [{ type: 'label' as const, label: t('automations.send.intake') }, ...intake.map(item)] : []),
					]
				: [
						{ type: 'label', label: t('automations.send.none') },
						{ label: t('automations.send.create'), icon: 'i-lucide-plus', to: '/automations' },
					]
		return { label: t('automations.send.action'), icon: 'i-lucide-workflow', children }
	}

	return {
		workflows: computed(() => workflows.value),
		send,
		menuItem,
		replacing: computed(() => replacing.value),
		replaceOpen: computed({
			get: () => !!replacing.value,
			set: (open: boolean) => { if (!open) replacing.value = null },
		}),
		replaceBusy: computed(() => busy.value),
		confirmReplace,
	}
}
