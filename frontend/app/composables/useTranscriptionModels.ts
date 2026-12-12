import * as Api from '~/api/generated'

/**
 * A worker connection's model list, shared by the Models section and the model picker so that a download or removal
 * finishing in one shows in the other. Every change to a list goes through `apply`, which keeps only the answer to the
 * newest request for that connection, so a slow answer from before the connection changed never replaces a newer list.
 */
export function useTranscriptionModels(connectionId: MaybeRefOrGetter<string | undefined>) {
	const lists = useState<Record<string, Api.TranscriptionModelsResponse>>('transcription-model-lists', () => ({}))
	const generations = useState<Record<string, number>>('transcription-model-generations', () => ({}))
	const list = computed(() => {
		const id = toValue(connectionId)
		return id ? lists.value?.[id] ?? null : null
	})

	function next(id: string) {
		const generation = (generations.value[id] ?? 0) + 1
		generations.value = { ...generations.value, [id]: generation }
		return generation
	}

	/** Runs a call that answers with the list and stores the answer if no newer call or `forget` came since. Returns whether it did. */
	async function apply(call: () => Promise<{ data: Api.TranscriptionModelsResponse }>) {
		const id = toValue(connectionId)
		if (!id) return false
		const generation = next(id)
		const { data } = await call()
		if (generations.value[id] !== generation) return false
		lists.value = { ...lists.value, [id]: data }
		return true
	}

	/** Drops the cached list and any answer still on its way, such as when the connection may point at another worker now. */
	function forget() {
		const id = toValue(connectionId)
		if (!id) return
		next(id)
		if (!(id in lists.value)) return
		const { [id]: _, ...rest } = lists.value
		lists.value = rest
	}

	function load() {
		const id = toValue(connectionId)
		return id ? apply(() => Api.listTranscriptionModels({ path: { id } })) : Promise.resolve(false)
	}

	return { list, apply, forget, load }
}
