import * as Api from '~/api/generated'

interface WorkflowLifecycleOptions {
	id: () => string
	workflow: Ref<WorkflowItem | null>
	/** Saves pending draft edits. */
	flush: () => Promise<void>
	/** Drops a waiting save and waits for one in flight. */
	settle: () => Promise<void>
	/** Drops a waiting save without sending it. */
	cancelSave: () => void
	/** Loads the server's draft again. */
	reload: () => Promise<void>
	/** Whether errors block publishing; shows them if so. */
	blocked: () => boolean
	/** Shows the issues from a rejected publish. */
	fromProblem: (e: unknown) => void
	/** Called after the server discarded the draft, before it is loaded again. */
	onDiscarded: () => void
}

/** Publishing, enabling, renaming, discarding, deleting and exporting a workflow. */
export function useWorkflowLifecycle(o: WorkflowLifecycleOptions) {
	const toast = useToast()
	const { t } = useI18n()

	const publishing = ref(false)
	async function publish() {
		publishing.value = true
		try {
			await o.flush()
			if (o.blocked()) return
			o.workflow.value = (await Api.publishWorkflow({ path: { id: o.id() } })).data
			toast.add({ title: t('automations.published'), description: o.workflow.value.enabled ? undefined : t('automations.publishedHelp'), color: 'success', icon: 'i-lucide-check' })
		}
		catch (e) {
			o.fromProblem(e)
			toast.add({ title: t('automations.publishError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
		finally {
			publishing.value = false
		}
	}

	const discardOpen = ref(false)
	async function discard() {
		try {
			await o.settle()
			await Api.discardWorkflowDraft({ path: { id: o.id() } })
			discardOpen.value = false
			o.onDiscarded()
			await o.reload()
		}
		catch (e) {
			toast.add({ title: t('automations.discardError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	const toggling = ref(false)
	async function setEnabled(enabled: boolean) {
		toggling.value = true
		try {
			o.workflow.value = (enabled
				? await Api.enableWorkflow({ path: { id: o.id() } })
				: await Api.disableWorkflow({ path: { id: o.id() }, body: { cancelRuns: false } })).data
		}
		catch (e) {
			toast.add({ title: t(enabled ? 'automations.enableError' : 'automations.disableError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
		finally {
			toggling.value = false
		}
	}

	async function rename(name: string) {
		try {
			o.workflow.value = (await Api.renameWorkflow({ path: { id: o.id() }, body: { name } })).data
		}
		catch (e) {
			toast.add({ title: t('automations.renameError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	const deleteOpen = ref(false)
	async function remove() {
		try {
			o.cancelSave()
			await Api.deleteWorkflow({ path: { id: o.id() } })
			deleteOpen.value = false
			await navigateTo('/automations')
		}
		catch (e) {
			toast.add({ title: t('automations.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	async function downloadTemplate() {
		try {
			await o.flush()
			const { data: template } = await Api.exportWorkflow({ path: { id: o.id() } })
			const slug = (o.workflow.value?.name ?? 'workflow').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'workflow'
			downloadJson(template, `${slug}.avenvail-template.json`)
		}
		catch (e) {
			toast.add({ title: t('automations.templates.downloadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	return {
		publishing: computed(() => publishing.value),
		publish,
		toggling: computed(() => toggling.value),
		setEnabled,
		rename,
		discardOpen,
		discard,
		deleteOpen,
		remove,
		downloadTemplate,
	}
}
