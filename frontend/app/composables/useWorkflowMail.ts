import * as Api from '~/api/generated'

export type WorkflowMailState = ReturnType<typeof useWorkflowMail>

/** How an Email received workflow's mailbox is doing, and the mail that waits to start it or couldn't. */
export function useWorkflowMail(workflow: () => WorkflowItem | null) {
	const notifyError = useErrorToast()
	const toast = useToast()
	const { t } = useI18n()

	const mail = ref<Api.MailStatus | null>(null)
	const busy = ref(false)
	const discarding = ref<'held' | 'failed' | null>(null)
	const listOpen = ref(false)
	const emails = ref<Api.PendingEmailItem[] | null>(null)
	const emailsError = ref<unknown>(null)
	const id = computed(() => workflow()?.id ?? '')
	const reads = computed(() => triggeredByEmail(workflow()?.triggerType ?? null))
	let latest = 0
	let latestEmails = 0
	const loads = ref(0)
	/** The first check starts moments after the workflow is turned on. Gives up after a minute, when no check seems to come. */
	const starting = computed(() => !!workflow()?.enabled && !!mail.value && !mail.value.lastCheckedAt && !mail.value.problem && loads.value < 30)
	const soon = computed(() => !!mail.value?.checking || starting.value)

	async function load() {
		const request = ++latest
		const data = await Api.getWorkflowMail({ path: { id: id.value } }).then(r => r.data, () => null)
		if (request !== latest) return
		loads.value++
		if (!data) return
		const changed = mail.value?.waiting !== data.waiting || mail.value.failed !== data.failed
		mail.value = data
		if (changed && listOpen.value) loadEmails()
	}

	async function loadEmails() {
		const request = ++latestEmails
		try {
			const { data } = await Api.listWorkflowMail({ path: { id: id.value } })
			if (request !== latestEmails) return
			emails.value = data.items
			emailsError.value = null
		}
		catch (e) {
			if (request === latestEmails) emailsError.value = e
		}
	}

	async function change(action: () => Promise<{ data: Api.MailStatus }>, error: string) {
		const changed = id.value
		busy.value = true
		try {
			const { data } = await action()
			if (changed !== id.value) return false
			latest++
			mail.value = data
			if (listOpen.value) await loadEmails()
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
		if (await change(() => Api.continueWorkflowMail({ path: { id: id.value } }), t('automations.mail.continueError'))) {
			toast.add({ title: t('automations.mail.continued'), color: 'success', icon: 'i-lucide-check' })
		}
	}

	async function discard() {
		const failed = discarding.value === 'failed'
		if (await change(() => Api.discardWorkflowMail({ path: { id: id.value }, query: { failed } }), t('automations.mail.discardError'))) discarding.value = null
	}

	const check = () => change(() => Api.checkWorkflowMail({ path: { id: id.value } }), t('automations.mail.checkError'))
	const retry = (email?: string) => change(() => Api.retryWorkflowMail({ path: { id: id.value }, query: { email } }), t('automations.mail.retryError'))
	const skip = (email: string) => change(() => Api.discardWorkflowMail({ path: { id: id.value }, query: { email } }), t('automations.mail.skipError'))

	watch(() => [id.value, workflow()?.enabled, workflow()?.publishedRevision, reads.value] as const, ([current], previous) => {
		if (current !== previous?.[0] || !reads.value) {
			latest++
			latestEmails++
			mail.value = null
			emails.value = null
			discarding.value = null
			listOpen.value = false
		}
		loads.value = 0
		if (reads.value) load()
	}, { immediate: true })
	watch(listOpen, (open) => {
		if (!open) return
		emails.value = null
		emailsError.value = null
		loadEmails()
	})
	useVisiblePoll(load, 30_000, () => reads.value && !soon.value)
	useVisiblePoll(load, 2000, () => reads.value && soon.value)

	return { mail: readonly(mail), busy: readonly(busy), discarding, listOpen, emails: readonly(emails), emailsError: readonly(emailsError), continueFromNow, discard, check, retry, skip }
}
