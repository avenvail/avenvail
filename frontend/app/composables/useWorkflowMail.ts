import * as Api from '~/api/generated'

/** Mail that waits to start an Email received workflow, and why new mail doesn't come in. */
export function useWorkflowMail(workflow: () => WorkflowItem) {
	const notifyError = useErrorToast()
	const toast = useToast()
	const { t } = useI18n()

	const mail = ref<Api.MailStatus | null>(null)
	const busy = ref(false)
	const discarding = ref<'held' | 'failed' | null>(null)
	const reads = computed(() => triggeredByEmail(workflow().triggerType))
	let latest = 0

	async function load() {
		const request = ++latest
		const data = await Api.getWorkflowMail({ path: { id: workflow().id } }).then(r => r.data, () => null)
		if (request === latest && data) mail.value = data
	}

	async function change(action: () => Promise<{ data: Api.MailStatus }>, error: string) {
		busy.value = true
		try {
			const { data } = await action()
			latest++
			mail.value = data
			return true
		}
		catch (e) {
			notifyError(error, e)
			return false
		}
		finally {
			busy.value = false
		}
	}

	async function continueFromNow() {
		if (await change(() => Api.continueWorkflowMail({ path: { id: workflow().id } }), t('automations.mail.continueError'))) {
			toast.add({ title: t('automations.mail.continued'), color: 'success', icon: 'i-lucide-check' })
		}
	}

	async function discard() {
		const failed = discarding.value === 'failed'
		if (await change(() => Api.discardWorkflowMail({ path: { id: workflow().id }, query: { failed } }), t('automations.mail.discardError'))) discarding.value = null
	}

	watch(() => [workflow().id, workflow().enabled, workflow().publishedRevision, reads.value] as const, ([id], previous) => {
		if (id !== previous?.[0] || !reads.value) {
			latest++
			mail.value = null
			discarding.value = null
		}
		if (reads.value) load()
	}, { immediate: true })
	useVisiblePoll(load, 30_000, () => reads.value)

	return { mail: readonly(mail), busy: readonly(busy), discarding, continueFromNow, discard }
}
