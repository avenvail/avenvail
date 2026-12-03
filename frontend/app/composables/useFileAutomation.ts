export function automationKey(status?: FileAutomationStatus | null) {
  return status ? `${status.state}:${status.running}:${status.runId ?? ''}` : ''
}

export function isRunningState(state: RunState) {
  return state === 'queued' || state === 'running' || state === 'retrying' || state === 'waiting' || state === 'canceling'
}

export function automationOf(runs: FileRunItem[]): FileAutomationStatus | null {
  const running = runs.filter(r => isRunningState(r.state)).length
  const attention = runs.find(r => r.state === 'needs_attention')
  if (running) return { state: 'running', running, runId: attention?.runId ?? null }
  if (attention) return { state: 'attention', running: 0, runId: attention.runId }
  const failed = runs
    .filter(r => r.state === 'failed' || r.state === 'completed_with_errors')
    .sort((a, b) => (b.completedAt ?? b.createdAt).localeCompare(a.completedAt ?? a.createdAt))[0]
  return failed ? { state: 'failed', running: 0, runId: failed.runId } : null
}

export async function fetchAutomation(ids: string[]) {
  const { items } = await api<{ items: { fileId: string, status: FileAutomationStatus }[] }>('/api/v1/files/automation', { query: { id: ids } })
  return new Map(items.map(i => [i.fileId, i.status]))
}

const firstDelay = 2000
const maxDelay = 5000

/** While the live stream is down, polls files whose workflows are running and reports each one whose status changes. */
export function useFileAutomation(files: () => FileItem[], onChanged: (id: string) => void) {
  const { connected } = useLiveEvents()
  let timer: ReturnType<typeof setTimeout> | undefined
  let delay = firstDelay
  const running = computed(() => files().filter(f => f.automation?.state === 'running').map(f => f.id))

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
      file.automation = { state: 'running', running: 1, runId: file.automation?.runId ?? null }
    }
  }

  onBeforeUnmount(() => clearTimeout(timer))
  return { markRunning }
}
