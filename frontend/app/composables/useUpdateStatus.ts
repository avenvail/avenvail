import * as Api from '~/api/generated'

/** Whether a newer Avenvail is out. Stays null for members and in the demo, which never ask. */
export function useUpdateStatus() {
	const me = useState<Me | null>('me')
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const switching = ref(false)
	const { demo } = useRuntimeConfig().public
	const { value: status, ensure } = useSharedCache<Api.UpdateStatus | null>('update-status', async () => (await Api.getUpdateStatus()).data, () => null)

	async function load() {
		if (demo || me.value?.role !== 'admin') return
		await ensure().catch(() => {})
	}

	/** Turns the daily check on or off, which also answers the one-time notice about it. */
	async function change(enabled: boolean) {
		switching.value = true
		try {
			status.value = (await Api.setUpdateCheck({ body: { enabled } })).data
		}
		catch (e) {
			notifyError(t('updates.check.error'), e)
		}
		finally {
			switching.value = false
		}
	}

	async function dismiss(version: string) {
		await Api.dismissUpdate({ body: { version } })
		if (status.value?.available?.version === version) status.value = { ...status.value, available: { ...status.value.available, dismissed: true } }
	}

	return { status, load, switching, change, dismiss }
}
