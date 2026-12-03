import * as Api from '~/api/generated'

export function useQuarantineCount() {
	const count = useState<number | null>('quarantine-count', () => null)
	let loading: Promise<void> | null = null

	function refresh() {
		loading ??= Api.listQuarantine()
			.then(({ data: items }) => { count.value = items.length })
			.catch(() => {})
			.finally(() => { loading = null })
		return loading
	}

	return { count, refresh }
}
