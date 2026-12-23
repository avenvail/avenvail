import * as Api from '~/api/generated'

/** How long to wait before each look for the answer of a check that was just queued. */
const followUps = [1000, 3000, 8000]

/** Whether a newer Avenvail is out. Null for members and in the demo, which never ask. */
export function useUpdateStatus() {
	const me = useState<Me | null>('me')
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const switching = ref(false)
	const { demo } = useRuntimeConfig().public
	const { value: cached, loaded, refresh, ensure } = useSharedCache<Api.UpdateStatus | null>('update-status', async () => (await Api.getUpdateStatus()).data, () => null)
	const allowed = computed(() => !demo && me.value?.role === 'admin')
	const status = computed(() => allowed.value ? cached.value : null)

	async function load() {
		if (allowed.value) return ensure().catch(() => {})
		cached.value = null
		loaded.value = false
	}

	async function awaitCheck(before: string | null) {
		for (const delay of followUps) {
			await new Promise(resolve => setTimeout(resolve, delay))
			if (!status.value?.enabled || status.value.checkedAt !== before) return
			await refresh().catch(() => {})
		}
	}

	/** Turns the daily check on or off, which also answers the one-time notice about it. */
	async function change(enabled: boolean) {
		switching.value = true
		try {
			const { data } = await Api.setUpdateCheck({ body: { enabled } })
			cached.value = data
			if (data.enabled) void awaitCheck(data.checkedAt)
		}
		catch (e) {
			notifyError(t('updates.check.error'), e)
			await refresh().catch(() => {})
		}
		finally {
			switching.value = false
		}
	}

	async function dismiss(version: string) {
		await Api.dismissUpdate({ body: { version } })
		if (cached.value?.available?.version === version) cached.value = { ...cached.value, available: { ...cached.value.available, dismissed: true } }
	}

	return { status, load, switching, change, dismiss }
}
