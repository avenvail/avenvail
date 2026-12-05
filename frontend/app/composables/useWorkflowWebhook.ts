import * as Api from '~/api/generated'

/** A workflow's webhook URL. The server shows a new URL once, so it's kept only until the workflow changes. */
export function useWorkflowWebhook(id: () => string) {
	const notifyError = useErrorToast()
	const { t } = useI18n()

	const status = ref<Api.HookStatus | null>(null)
	const url = ref<string | null>(null)
	const busy = ref(false)

	async function load() {
		try {
			status.value = (await Api.getWorkflowWebhook({ path: { id: id() } })).data
		}
		catch (e) {
			notifyError(t('automations.webhook.loadError'), e)
		}
	}

	async function create() {
		busy.value = true
		try {
			const created = (await Api.createWorkflowWebhook({ path: { id: id() } })).data
			url.value = created.url
			status.value = { exists: true, createdAt: created.createdAt, lastUsedAt: null }
			return true
		}
		catch (e) {
			notifyError(t('automations.webhook.createError'), e)
			return false
		}
		finally {
			busy.value = false
		}
	}

	async function remove() {
		busy.value = true
		try {
			await Api.deleteWorkflowWebhook({ path: { id: id() } })
			url.value = null
			status.value = { exists: false, createdAt: null, lastUsedAt: null }
			return true
		}
		catch (e) {
			notifyError(t('automations.webhook.deleteError'), e)
			return false
		}
		finally {
			busy.value = false
		}
	}

	watch(id, () => {
		url.value = null
		status.value = null
		load()
	}, { immediate: true })

	return { status: readonly(status), url: readonly(url), busy: readonly(busy), load, create, remove }
}
