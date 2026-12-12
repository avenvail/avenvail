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
	const live = useLiveEvents()
	let generation = 0

	async function load() {
		const id = fileId()
		const current = ++generation
		if (!id || !enabled()) {
			transcript.value = null
			return
		}
		try {
			const { data } = await Api.getTranscript({ path: { fileId: id } })
			if (current === generation && fileId() === id) transcript.value = data ?? null
		}
		catch {
			if (current === generation) transcript.value = null
		}
	}

	watch(fileId, (id, previous) => {
		if (id !== previous) transcript.value = null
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

	return { transcript, captions, load }
}
