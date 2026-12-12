import * as Api from '~/api/generated'

/**
 * A worker connection's model list, shared by the Models section and the model picker so that a download or removal
 * finishing in one shows in the other.
 */
export function useTranscriptionModels(connectionId: MaybeRefOrGetter<string | undefined>) {
	const lists = useState<Record<string, Api.TranscriptionModelsResponse>>('transcription-model-lists', () => ({}))
	const list = computed(() => {
		const id = toValue(connectionId)
		return id ? lists.value?.[id] ?? null : null
	})

	function set(data: Api.TranscriptionModelsResponse) {
		const id = toValue(connectionId)
		if (id) lists.value = { ...lists.value, [id]: data }
	}

	/** Drops the cached list, such as when the connection may point at another worker now. */
	function forget() {
		const id = toValue(connectionId)
		if (!id || !(id in lists.value)) return
		const { [id]: _, ...rest } = lists.value
		lists.value = rest
	}

	/** Fetches the list; callers that may be outdated by the time it arrives apply it with `set` themselves. */
	async function fetch() {
		const id = toValue(connectionId)
		if (!id) throw new Error('No connection')
		return await Api.listTranscriptionModels({ path: { id } })
	}

	async function load() {
		if (!toValue(connectionId)) return
		set((await fetch()).data)
	}

	return { list, set, forget, fetch, load }
}
