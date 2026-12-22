import { fromDate } from '@internationalized/date'
import * as Api from '~/api/generated'

// The anonymous catalog is shared by setup, preferences, and all the fields in an editor.
let request: Promise<Api.TimeZoneList> | undefined

export function useTimeZones() {
	const me = useState<Me | null>('me')
	const catalog = useState<Api.TimeZoneList | null>('time-zones', () => null)
	const failed = useState('time-zones-error', () => false)
	async function load() {
		if (import.meta.server || catalog.value) return
		failed.value = false
		try {
			request ??= Api.listTimeZones().then(r => r.data).finally(() => { request = undefined })
			catalog.value = await request
		}
		catch {
			failed.value = true
		}
	}
	onMounted(load)

	const serverZone = computed(() => me.value?.defaultTimeZone ?? catalog.value?.defaultTimeZone ?? 'UTC')
	const accountZone = computed(() => me.value?.timeZone || serverZone.value)
	const accountSource = computed<'account' | 'server' | 'fallback'>(() => me.value?.timeZone ? 'account' : catalog.value?.defaultTimeZoneSource ?? 'server')
	const items = computed(() => catalog.value?.items ?? [])
	const detected = computed(() => items.value.length ? detectedTimeZone(items.value.map(z => z.id)) : null)
	const offsets = computed(() => new Map(items.value.map(z => [z.id, z.offsetMinutes])))
	function label(id: string) {
		try {
			// A saved alias may be supported without appearing in the picker.
			const minutes = offsets.value.get(id) ?? fromDate(new Date(), id).offset / 60000
			return `${id} (${utcOffsetLabel(minutes)})`
		}
		catch {
			return id
		}
	}

	return { serverZone, accountZone, accountSource, items, detected, label, load, failed }
}
