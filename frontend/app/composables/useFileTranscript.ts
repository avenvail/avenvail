import * as Api from '~/api/generated'
import type { TranscriptItem } from '~/api/generated'
import type { LiveChange } from '~/utils/live'

/** Whether a live change can have touched the file's transcript: only transcript changes, or a change that names no reason. */
export function touchesTranscript(change: LiveChange, fileId: string) {
	if (change.fileIds && !change.fileIds.includes(fileId)) return false
	return !change.reasons?.length || change.reasons.includes('transcript')
}

/** A file's transcript, kept current as transcriptions finish, plus the captions track the players use. */
export function useFileTranscript(fileId: () => string | null | undefined, enabled: () => boolean = () => true) {
	const transcript = ref<TranscriptItem | null>(null)
	const loading = ref(false)
	const error = ref<string | null>(null)
	const live = useLiveEvents()
	let generation = 0

	async function load() {
		const id = fileId()
		const current = ++generation
		if (!id || !enabled()) {
			transcript.value = null
			loading.value = false
			error.value = null
			return
		}
		loading.value = true
		try {
			const { data } = await Api.getTranscript({ path: { fileId: id } })
			if (current !== generation || fileId() !== id) return
			transcript.value = data ?? null
			error.value = null
		}
		catch (e) {
			if (current !== generation || fileId() !== id) return
			transcript.value = null
			error.value = problemMessage(e)
		}
		finally {
			if (current === generation && fileId() === id) loading.value = false
		}
	}

	watch(fileId, (id, previous) => {
		if (id === previous) return
		++generation
		loading.value = false
		transcript.value = null
		error.value = null
	}, { flush: 'sync' })
	watch([fileId, enabled], load, { immediate: true })
	live.on('files.changed', (change) => {
		const id = fileId()
		if (id && touchesTranscript(change, id)) void load()
	})
	live.onResync(() => void load())

	const captions = computed(() => {
		const item = transcript.value
		const id = fileId()
		if (!id || !item || item.state !== 'current' || !item.hasTimings) return null
		return {
			src: `/api/v1/files/${id}/transcript.vtt?r=${item.revision}`,
			srclang: item.outputLanguage ?? item.language ?? undefined,
		}
	})

	return { transcript, loading, error, captions, load }
}
