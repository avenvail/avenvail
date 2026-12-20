import * as Api from '~/api/generated'

export function automationKey(status?: FileAutomationStatus | null) {
	return status ? `${status.state}:${status.running}:${status.runId ?? ''}:${status.processing?.join('|') ?? ''}:${status.startsWhenProcessed}` : ''
}

/** The part of a status that comes from workflow runs, to compare with one made from a file's runs by {@link automationOf}. */
export function workflowKey(status?: FileAutomationStatus | null) {
	if (!status) return ''
	const state = status.state === 'processing' ? (status.runId ? 'failed' : null) : status.state
	return state ? `${state}:${status.running}:${status.runId ?? ''}` : ''
}

/** Whether the file has a workflow running or file processing at work, so its status will change by itself. */
export function isBusy(status?: FileAutomationStatus | null) {
	return status?.state === 'running' || !!status?.processing?.length
}

export function isRunningState(state: RunState) {
	return state === 'queued' || state === 'running' || state === 'retrying' || state === 'waiting' || state === 'canceling'
}

export function automationOf(runs: FileRunItem[]): FileAutomationStatus | null {
	const running = runs.filter(r => isRunningState(r.state)).length
	const attention = runs.find(r => r.state === 'needs_attention')
	if (running) return { state: 'running', running, runId: attention?.runId ?? null, processing: null, startsWhenProcessed: false }
	if (attention) return { state: 'attention', running: 0, runId: attention.runId, processing: null, startsWhenProcessed: false }
	const failed = runs
		.filter(r => r.state === 'failed' || r.state === 'completed_with_errors')
		.sort((a, b) => (b.completedAt ?? b.createdAt).localeCompare(a.completedAt ?? a.createdAt))[0]
	return failed ? { state: 'failed', running: 0, runId: failed.runId, processing: null, startsWhenProcessed: false } : null
}

export async function fetchAutomation(ids: string[]) {
	const { items } = (await Api.getFilesAutomation({ query: { id: ids } })).data
	return new Map(items.map(i => [i.fileId, i.status]))
}

const firstDelay = 2000
const maxDelay = 5000

/** While the live stream is down, polls files whose workflows are running or whose processing is at work, and reports each one whose status changes. */
export function useFileAutomation(files: () => FileItem[], onChanged: (id: string) => void) {
	const { connected } = useLiveEvents()
	let timer: ReturnType<typeof setTimeout> | undefined
	let delay = firstDelay
	const running = computed(() => files().filter(f => isBusy(f.automation)).map(f => f.id))

	function schedule() {
		clearTimeout(timer)
		if (running.value.length && !connected.value) timer = setTimeout(poll, delay)
	}

	async function poll() {
		const ids = running.value.slice(0, 200)
		try {
			const statuses = await fetchAutomation(ids)
			for (const id of ids) {
				const file = files().find(f => f.id === id)
				const next = statuses.get(id) ?? null
				if (!file || automationKey(next) === automationKey(file.automation)) continue
				file.automation = next
				onChanged(id)
			}
		}
		catch { /* try again on the next poll */ }
		delay = Math.min(delay * 1.5, maxDelay)
		schedule()
	}

	watch([() => running.value.join(), connected], ([now, on], [before, wasOn]) => {
		if (now === before && on === wasOn) return
		delay = firstDelay
		schedule()
	}, { immediate: true })

	function markRunning(ids: string[]) {
		for (const file of files()) {
			if (!ids.includes(file.id) || file.automation?.state === 'running') continue
			file.automation = { state: 'running', running: 1, runId: file.automation?.runId ?? null, processing: file.automation?.processing ?? null, startsWhenProcessed: file.automation?.startsWhenProcessed ?? false }
		}
	}

	onBeforeUnmount(() => clearTimeout(timer))
	return { markRunning }
}
