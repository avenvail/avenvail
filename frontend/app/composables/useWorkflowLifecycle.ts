import * as Api from '~/api/generated'

interface WorkflowLifecycleOptions {
	id: () => string
	workflow: Ref<WorkflowItem | null>
	/** Saves pending draft edits. */
	flush: () => Promise<void>
	/** Drops a waiting save and waits for one in flight. */
	settle: () => Promise<void>
	/** Loads the server's draft again. */
	reload: () => Promise<void>
	/** Whether errors block publishing; shows them if so. */
	blocked: () => boolean
	/** Checked after the last save, which may have upgraded the draft. */
	needsDateConfirmation: () => boolean
	onPublished: () => void
	/** Shows the issues from a rejected publish. */
	fromProblem: (e: unknown) => void
	/** Called after the server discarded the draft, before it is loaded again. */
	onDiscarded: () => void
}

/** Publishing, enabling, assistant access, renaming, discarding, deleting and exporting a workflow. */
export function useWorkflowLifecycle(o: WorkflowLifecycleOptions) {
	const toast = useToast()
	const notifyError = useErrorToast()
	const { t } = useI18n()

	const publishing = ref(false)
	const confirmDatesOpen = ref(false)
	async function publish(datesConfirmed = false) {
		publishing.value = true
		try {
			await o.flush()
			if (o.blocked()) return
			if (!datesConfirmed && o.needsDateConfirmation()) {
				confirmDatesOpen.value = true
				return
			}
			o.workflow.value = (await Api.publishWorkflow({ path: { id: o.id() } })).data
			confirmDatesOpen.value = false
			o.onPublished()
			toast.add({ title: t('automations.published'), description: o.workflow.value.enabled ? undefined : t('automations.publishedHelp'), color: 'success', icon: 'i-lucide-check' })
		}
		catch (e) {
			o.fromProblem(e)
			notifyError(t('automations.publishError'), e)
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
			notifyError(t('automations.discardError'), e)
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
			notifyError(t(enabled ? 'automations.enableError' : 'automations.disableError'), e)
		}
		finally {
			toggling.value = false
		}
	}

	const allowing = ref(false)
	async function setAllowAssistants(allowed: boolean) {
		allowing.value = true
		try {
			o.workflow.value = (await Api.allowWorkflowAssistants({ path: { id: o.id() }, body: { allowed } })).data
		}
		catch (e) {
			notifyError(t('automations.settings.assistants.error'), e)
		}
		finally {
			allowing.value = false
		}
	}

	async function rename(name: string) {
		try {
			o.workflow.value = (await Api.renameWorkflow({ path: { id: o.id() }, body: { name } })).data
		}
		catch (e) {
			notifyError(t('automations.renameError'), e)
		}
	}

	const deleteOpen = ref(false)
	async function remove() {
		try {
			await o.settle()
			await Api.deleteWorkflow({ path: { id: o.id() } })
			deleteOpen.value = false
			await navigateTo('/automations')
		}
		catch (e) {
			notifyError(t('automations.deleteError'), e)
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
			notifyError(t('automations.templates.downloadError'), e)
		}
	}

	return {
		publishing: computed(() => publishing.value),
		confirmDatesOpen,
		publish,
		toggling: computed(() => toggling.value),
		setEnabled,
		allowing: computed(() => allowing.value),
		setAllowAssistants,
		rename,
		discardOpen,
		discard,
		deleteOpen,
		remove,
		downloadTemplate,
	}
}
