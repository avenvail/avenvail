import type * as Api from '~/api/generated'

let runs = 0

/** Runs changes to many files or links one at a time, whichever page started them, with a progress toast when one takes several requests. */
export function useBulkRun() {
	const toast = useToast()
	const { t } = useI18n()
	const busy = useState('bulk-busy', () => false)

	/** Whether another change is still running; says so when it is. */
	function blocked() {
		if (busy.value) toast.add({ id: 'bulk-blocked', title: t('bulk.busy'), description: t('bulk.busyHelp'), color: 'warning', icon: 'i-lucide-hourglass' })
		return busy.value
	}

	/** Returns null without running the action when another change is still running. */
	async function run<T>(total: number, batchSize: number, action: (onProgress: (done: number) => void) => Promise<T>): Promise<T | null> {
		if (blocked()) return null
		busy.value = true
		const visible = total > batchSize
		// Removing a toast takes effect after its animation, so each run has its own.
		const progressToast = `bulk-progress-${++runs}`
		const progress = (done: number) => ({
			title: t('bulk.working', { n: total }, total),
			description: t('bulk.workingDone', { done, total }),
			duration: 0,
		})
		if (visible) toast.add({ ...progress(0), id: progressToast, icon: 'i-lucide-loader-circle', color: 'neutral', close: false, ui: { icon: 'animate-spin' } })
		try {
			return await action((done) => { if (visible) toast.update(progressToast, progress(done)) })
		}
		finally {
			if (visible) {
				// Nuxt UI ignores a removal in the same tick as an update.
				await nextTick()
				toast.remove(progressToast)
			}
			busy.value = false
		}
	}

	function sendAll(ids: string[], send: (ids: string[]) => Promise<{ data: Api.BulkResult }>) {
		return run(ids.length, bulkBatchSize, onProgress => sendInBatches(ids, send, onProgress))
	}

	return { busy: readonly(busy), blocked, run, sendAll }
}
