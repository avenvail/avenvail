import * as Api from '~/api/generated'

export function useSaveTimeZone({ onlyIfUnset = false } = {}) {
	const me = useState<Me | null>('me')
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const saving = ref(false)

	async function save(timeZone: string | null) {
		const account = me.value
		if (!account || saving.value) return false
		saving.value = true
		try {
			await Api.setTimeZone({ body: { timeZone, onlyIfUnset } })
			if (me.value?.id !== account.id) return false
			me.value = { ...me.value, timeZone, timeZoneNoticePending: false }
			return true
		}
		catch (error) {
			// A choice made on another device takes precedence over a stale notice.
			if (onlyIfUnset && (error as { statusCode?: number }).statusCode === 409 && me.value?.id === account.id) {
				const updated = await Api.getMe().catch(() => null)
				if (updated && me.value?.id === account.id) {
					me.value = updated.data
					return false
				}
			}
			notifyError(t('preferences.saveError'), error)
			return false
		}
		finally {
			saving.value = false
		}
	}

	return { saving, save }
}
