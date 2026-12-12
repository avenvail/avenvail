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

	async function load() {
		const id = toValue(connectionId)
		if (!id) return
		set((await Api.listTranscriptionModels({ path: { id } })).data)
	}

	return { list, set, load }
}
