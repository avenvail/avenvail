import * as Api from '~/api/generated'
import type { FileTranscriptionStatus } from '~/api/generated'

/** A file's running or failed transcription, kept current by live updates, with cancelling for whoever may. */
export function useFileTranscriptionStatus(fileId: () => string | null | undefined, enabled: () => boolean) {
	const { t } = useI18n()
	const showError = useErrorToast()
	const live = useLiveEvents()
	const status = ref<FileTranscriptionStatus | null>(null)
	const cancelling = ref(false)
	let generation = 0

	async function load() {
		const id = fileId()
		const current = ++generation
		if (!id || !enabled()) {
			status.value = null
			return
		}
		try {
			const { data } = await Api.getFileTranscription({ path: { fileId: id } })
			if (current === generation && fileId() === id) status.value = data
		}
		catch {
			if (current === generation && fileId() === id) status.value = null
		}
	}

	watch(fileId, (id, previous) => {
		if (id === previous) return
		++generation
		status.value = null
		cancelling.value = false
	}, { flush: 'sync' })
	watch([fileId, enabled], load, { immediate: true })
	live.on('files.changed', (change) => {
		const id = fileId()
		if (id && (!change.fileIds || change.fileIds.includes(id))) void load()
	})
	live.onResync(() => { void load() })
	useFallbackPoll(load, 5_000, () => !!status.value?.active)

	async function cancel() {
		const id = fileId()
		const active = status.value?.active
		if (!id || !active) return
		cancelling.value = true
		try {
			if (active.consumerId) await Api.withdrawFileTranscription({ path: { fileId: id, consumerId: active.consumerId } })
			else await Api.cancelTranscriptionJob({ path: { jobId: active.jobId } })
			if (fileId() === id) await load()
		}
		catch (e) {
			if (fileId() === id) showError(t('transcription.status.cancelError'), e)
		}
		finally {
			if (fileId() === id) cancelling.value = false
		}
	}

	return { status, cancelling, load, cancel }
}
