export type UploadStatus = 'queued' | 'uploading' | 'processing' | 'done' | 'failed' | 'canceled' | 'quarantined' | 'discarded'

export interface UploadJob {
  id: number
  name: string
  size: number
  progress: number
  phase: UploadPhase
  status: UploadStatus
  error: string | null
  fileId: string | null
  shareUrl: string | null
}

const concurrency = 2

export function useUploads(onUploaded: () => void) {
  const { t } = useI18n()
  const jobs = ref<UploadJob[]>([])
  const files = new Map<number, File>()
  const folders = new Map<number, string | null>()
  const aborts = new Map<number, () => void>()
  let nextId = 0

  const active = computed(() => jobs.value.filter(j => j.status === 'queued' || j.status === 'uploading').length)
  const counts = computed(() => {
    const c: Record<UploadStatus, number> = { queued: 0, uploading: 0, processing: 0, done: 0, failed: 0, canceled: 0, quarantined: 0, discarded: 0 }
    for (const j of jobs.value) c[j.status]++
    return c
  })
  const progress = computed(() => {
    const live = jobs.value.filter(j => j.status !== 'canceled' && j.status !== 'failed')
    const total = live.reduce((sum, j) => sum + j.size, 0)
    if (total === 0) return null
    return live.reduce((sum, j) => sum + j.size * (j.status === 'done' ? 1 : j.progress), 0) / total
  })

  function add(list: Iterable<File>, folderId: string | null = null) {
    for (const file of list) {
      const id = nextId++
      files.set(id, file)
      folders.set(id, folderId)
      jobs.value.push({ id, name: file.name || t('files.pastedFile'), size: file.size, progress: 0, phase: 'sending', status: 'queued', error: null, fileId: null, shareUrl: null })
    }
    pump()
  }

  function pump() {
    let running = jobs.value.filter(j => j.status === 'uploading').length
    for (const job of jobs.value) {
      if (running >= concurrency) return
      if (job.status !== 'queued') continue
      running++
      start(job.id)
    }
  }

  function find(id: number) {
    return jobs.value.find(j => j.id === id)
  }

  async function start(id: number) {
    const job = find(id)
    const file = files.get(id)
    if (!job || !file) return
    job.status = 'uploading'
    job.phase = 'sending'
    const { result, abort } = uploadFile(file, (p) => {
      const j = find(id)
      if (j) j.progress = p
    }, folders.get(id) ?? null, (phase) => {
      const j = find(id)
      if (j) j.phase = phase
    })
    aborts.set(id, abort)
    try {
      const uploaded = await result
      const j = find(id)
      if (j) {
        j.fileId = uploaded.id
        j.shareUrl = uploaded.shareUrl
      }
      files.delete(id)
      if (uploaded.state === 'pending') {
        setStatus(id, 'processing')
        follow(id, uploaded.id)
      }
      else {
        setStatus(id, 'done')
        onUploaded()
      }
    }
    catch (e) {
      const err = e as Error
      const canceled = err.name === 'AbortError'
      setStatus(id, canceled ? 'canceled' : 'failed', canceled ? null : err.message)
      if (canceled) files.delete(id)
    }
    finally {
      aborts.delete(id)
      pump()
    }
  }

  const live = useLiveEvents()
  const waiters = new Map<string, () => void>()
  const wake = (change: LiveChange) => { for (const fileId of change.fileIds ?? []) waiters.get(fileId)?.() }
  live.on('quarantine.changed', wake)
  live.on('files.changed', wake)
  live.onResync(() => { for (const done of [...waiters.values()]) done() })

  function wait(fileId: string, ms: number) {
    return new Promise<void>((resolve) => {
      const timer = setTimeout(done, ms)
      function done() {
        clearTimeout(timer)
        waiters.delete(fileId)
        resolve()
      }
      waiters.set(fileId, done)
    })
  }

  /** An intake workflow is still processing the upload; its links work once it's saved. */
  async function follow(id: number, fileId: string) {
    for (let delay = 2000; find(id)?.status === 'processing'; delay = Math.min(delay * 1.5, 5000)) {
      await wait(fileId, live.connected.value ? 30_000 : delay)
      try {
        const { state } = await api<UploadState>(`/api/v1/uploads/${fileId}/state`)
        if (state === 'pending') continue
        setStatus(id, state === 'active' ? 'done' : state === 'quarantined' ? 'quarantined' : 'discarded')
        if (state === 'active') onUploaded()
      }
      catch { /* keep polling; the queue shows processing until the state is known */ }
    }
  }

  function setStatus(id: number, status: UploadStatus, error: string | null = null) {
    const job = find(id)
    if (!job) return
    job.status = status
    job.error = error
  }

  function cancel(id: number) {
    const job = find(id)
    if (!job) return
    if (job.status === 'uploading') {
      aborts.get(id)?.()
    }
    else if (job.status === 'queued') {
      files.delete(id)
      job.status = 'canceled'
    }
  }

  function retry(id: number) {
    const job = find(id)
    if (!job || job.status !== 'failed' || !files.has(id)) return
    job.status = 'queued'
    job.error = null
    pump()
  }

  function retryFailed() {
    for (const j of jobs.value) {
      if (j.status === 'failed') retry(j.id)
    }
  }

  function dismiss(id: number) {
    files.delete(id)
    jobs.value = jobs.value.filter(j => j.id !== id)
  }

  function clearFinished() {
    for (const j of jobs.value) {
      if (j.status !== 'queued' && j.status !== 'uploading') files.delete(j.id)
    }
    jobs.value = jobs.value.filter(j => j.status === 'queued' || j.status === 'uploading')
  }

  const folderOf = (id: number) => folders.get(id) ?? null

  return { jobs, active, counts, progress, add, cancel, retry, retryFailed, dismiss, clearFinished, folderOf }
}
