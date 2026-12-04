import type { ContextMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

/** Active workflows that chosen files can be sent to, and starting them. */
export function useSendToWorkflow(markRunning: (ids: string[]) => void) {
	const toast = useToast()
	const notifyError = useErrorToast()
	const { t } = useI18n()
	const live = useLiveEvents()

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
		try {
			const { data: result } = await Api.runWorkflow({ path: { id: workflow.id }, body: { fileIds } })
			markRunning(result.runs.map(r => r.fileId))
			toast.add({
				title: t('automations.started', { n: result.runs.length, name: workflow.name }, result.runs.length),
				description: result.skipped.length ? t('automations.skipped', result.skipped.length) : undefined,
				color: 'success',
				icon: 'i-lucide-check',
				actions: [{ label: t('automations.viewRuns'), color: 'neutral', variant: 'outline', to: `/automations/${workflow.id}?tab=runs` }],
			})
		}
		catch (e) {
			notifyError(t('automations.runError'), e)
			load()
		}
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
