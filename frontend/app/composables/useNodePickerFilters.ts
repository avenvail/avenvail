/**
 * The Add a step browser's filters. Only the Ready to use choice is remembered, per user; Requires setup and integrations last
 * until the browser closes.
 */
export function useNodePickerFilters() {
	const me = useState<Me | null>('me')
	const key = computed(() => `avenvail.picker.ready.${me.value?.id ?? 'anonymous'}`)
	const filters = ref<NodePickerFilters>({ ...noFilters })

	const ready = computed({
		get: () => filters.value.availability === 'ready',
		set: (value: boolean) => setAvailability(value ? 'ready' : 'all'),
	})

	/** Selected integrations plus Requires setup; Ready to use shows in its own checkbox. */
	const count = computed(() => filters.value.integrations.length + (filters.value.availability === 'setup' ? 1 : 0))
	const active = computed(() => anyFilters(filters.value))

	function restore() {
		filters.value = { availability: readStored(key.value) === 'true' ? 'ready' : 'all', integrations: [] }
	}

	function setAvailability(availability: AvailabilityFilter) {
		filters.value = { ...filters.value, availability }
		if (availability !== 'setup') writeStored(key.value, String(availability === 'ready'))
	}

	/** Leaves Requires setup for All steps without touching the remembered Ready to use choice. */
	function clearSetup() {
		if (filters.value.availability === 'setup') filters.value = { ...filters.value, availability: 'all' }
	}

	function setIntegrations(integrations: string[]) {
		filters.value = { ...filters.value, integrations }
	}

	function removeIntegration(id: string) {
		setIntegrations(filters.value.integrations.filter(i => i !== id))
	}

	function clear() {
		const wasReady = filters.value.availability === 'ready'
		filters.value = { ...noFilters }
		if (wasReady) writeStored(key.value, 'false')
	}

	return { filters, ready, count, active, restore, setAvailability, clearSetup, setIntegrations, removeIntegration, clear }
}
