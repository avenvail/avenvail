// Hand-written types until the generated OpenAPI client replaces them (A01/A09).
export interface Me {
  id: string
  name: string
  role: 'admin' | 'member'
}

export interface UserAccount {
  id: string
  userName: string
  role: 'admin' | 'member'
  status: 'active' | 'disabled' | 'pending'
  createdAt: string
  lastSignInAt: string | null
  setupLinkExpiresAt: string | null
  fileCount: number
  storageBytes: number
}

export type JobState = 'queued' | 'running' | 'succeeded' | 'failed'

export interface JobItem {
  id: string
  type: string
  state: JobState
  attempts: number
  maxAttempts: number
  lastError: string | null
  createdAt: string
  dueAt: string
  startedAt: string | null
  completedAt: string | null
}

export interface RecurringJobItem {
  type: string
  intervalSeconds: number
  lastRunAt: string | null
  lastState: JobState | null
  nextRunAt: string | null
  running: boolean
}

export interface JobOverview {
  counts: { queued: number, running: number, failed: number }
  recurring: RecurringJobItem[]
}

export interface SetupLink {
  setupUrl: string
  expiresAt: string
}

export interface FileItem {
  id: string
  name: string
  mimeType: string
  size: number
  createdAt: string
  revision: number
  folderId: string | null
  tags: TagRef[]
  contentUrl: string
  shareUrl: string | null
  thumbnailUrl: string | null
  width: number | null
  height: number | null
  takenAt: string | null
}

export interface TagRef {
  id: string
  name: string
}

export interface Tag extends TagRef {
  fileCount: number
  createdAt: string
}

export interface FilePage {
  items: FileItem[]
  nextCursor: string | null
  total?: number | null
}

export interface Share {
  id: string
  url: string
  rawUrl: string
  createdAt: string
  expiresAt: string | null
  revokedAt: string | null
  active: boolean
}

export interface SharedLink extends Share {
  file: { id: string, name: string, mimeType: string, size: number }
}

export interface SharedLinkPage {
  items: SharedLink[]
  nextCursor: string | null
}

export interface FileDetail {
  id: string
  name: string
  originalName: string
  mimeType: string
  size: number
  createdAt: string
  revision: number
  folderId: string | null
  tags: TagRef[]
  contentUrl: string
  thumbnailUrl: string | null
  width: number | null
  height: number | null
  takenAt: string | null
  processing: ProcessingRun[]
  shares: Share[]
}

export interface ProcessingRun {
  processor: string
  state: 'queued' | 'succeeded' | 'failed'
  error: string | null
  updatedAt: string
}

export interface Folder {
  id: string
  parentId: string | null
  name: string
  createdAt: string
  revision: number
  fileCount: number
}

export interface ApiToken {
  id: string
  name: string
  identifier: string
  scopes: string[]
  createdAt: string
  expiresAt: string | null
  linkExpiresInDays: number | null
  lastUsedAt: string | null
  revokedAt: string | null
}

export interface CreatedToken {
  id: string
  name: string
  identifier: string
  scopes: string[]
  createdAt: string
  expiresAt: string | null
  linkExpiresInDays: number | null
  token: string
}

export interface UploadResponse {
  id: string
  name: string
  mimeType: string
  size: number
  url: string
  shareUrl: string | null
  thumbnailUrl: string | null
  deletionUrl: string
}

export interface InstanceInfo {
  version: string
  baseUrl: string
  uploadUrl: string
  maxUploadBytes: number
  trashRetentionDays: number
  storage: null | {
    provider: string
    endpoint: string | null
    bucket: string | null
    prefix: string | null
    availableBytes: number | null
  }
}

export interface TrashItem {
  id: string
  kind: 'file' | 'folder'
  name: string
  mimeType: string | null
  size: number
  fileCount: number
  trashedAt: string
  purgeAt: string
  revokedShares: number
}

export interface TrashPage {
  items: TrashItem[]
  nextCursor: string | null
  count: number
  totalSize: number
  retentionDays: number
}

export interface StorageTestResult {
  ok: boolean
  provider: string
  steps: { name: string, ok: boolean, elapsedMs: number, error: string | null }[]
}

export interface Problem {
  status: number
  code?: string
  args?: Record<string, unknown>
  detail?: string
  traceId?: string
}

/** Every unsafe request must carry this header (CSRF control, docs/adr/0003). */
export const csrfHeaders = { 'X-Tessra-Request': '1' } as const

export const api = $fetch.create({
  credentials: 'same-origin',
  headers: csrfHeaders,
  async onResponseError({ response }) {
    if (response.status === 401 && !['/login', '/setup', '/join'].includes(useRoute().path)) {
      useState<Me | null>('me').value = null
      await navigateTo('/login')
    }
  },
})

function i18n() {
  return useNuxtApp().$i18n
}

/** Translates a problem by its code; `detail` (always English) is only the fallback for codes the UI does not know. */
export function translateProblem(problem: Partial<Problem> | undefined, fallback: string = i18n().t('errors.generic')): string {
  const key = `apiErrors.${problem?.code}`
  if (problem?.code && i18n().te(key, 'en')) {
    const args: Record<string, unknown> = { ...problem.args }
    if (typeof args.maxBytes === 'number') args.limit = formatBytes(args.maxBytes)
    return i18n().t(key, args)
  }
  return problem?.detail ?? fallback
}

export function problemMessage(error: unknown): string {
  return translateProblem((error as { data?: Problem })?.data)
}

/**
 * Multipart upload with progress. XHR is used because fetch() cannot report upload progress.
 * Returns an abort function alongside the result promise.
 */
export function uploadFile(file: File, onProgress: (fraction: number) => void, folderId: string | null = null) {
  const xhr = new XMLHttpRequest()
  const result = new Promise<UploadResponse>((resolve, reject) => {
    xhr.open('POST', folderId ? `/api/v1/uploads?folderId=${encodeURIComponent(folderId)}` : '/api/v1/uploads')
    for (const [name, value] of Object.entries(csrfHeaders)) xhr.setRequestHeader(name, value)
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable) onProgress(e.loaded / e.total)
    }
    xhr.onload = () => {
      if (xhr.status >= 200 && xhr.status < 300) return resolve(JSON.parse(xhr.responseText) as UploadResponse)
      const fallback = i18n().t('errors.uploadFailed', { status: xhr.status })
      let message = fallback
      try {
        message = translateProblem(JSON.parse(xhr.responseText) as Problem, fallback)
      }
      catch { /* non-JSON error body */ }
      reject(new Error(message))
    }
    xhr.onerror = () => reject(new Error(i18n().t('errors.uploadNetwork')))
    xhr.onabort = () => reject(new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError'))
    const body = new FormData()
    body.append('file', file)
    xhr.send(body)
  })
  return { result, abort: () => xhr.abort() }
}

/** The browser's regional variant when it matches the UI language (en-GB dates for en), else the UI language. */
export function formatLocale(): string {
  const language = i18n().locale.value
  const base = language.split('-')[0]
  return navigator.languages.find(l => l.split('-')[0] === base) ?? language
}

export function formatDate(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString(formatLocale(), { dateStyle: 'medium', timeStyle: 'short' }) : i18n().t('common.never')
}

/** Capture times are the camera's wall clock with no time zone, so they are shown as stored. */
export function formatTakenAt(iso: string): string {
  return new Date(iso).toLocaleString(formatLocale(), { dateStyle: 'medium', timeStyle: 'short', timeZone: 'UTC' })
}

export function formatDay(iso: string): string {
  const date = new Date(iso)
  const days = Math.round((new Date().setHours(0, 0, 0, 0) - new Date(date).setHours(0, 0, 0, 0)) / 86_400_000)
  if (days === 0) return i18n().t('common.today')
  if (days === 1) return i18n().t('common.yesterday')
  return date.toLocaleDateString(formatLocale(), { dateStyle: 'medium' })
}

export function formatBytes(bytes: number): string {
  const units = ['bytes', 'KiB', 'MiB', 'GiB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  const digits = unit === 0 ? 0 : 1
  const formatted = new Intl.NumberFormat(formatLocale(), { minimumFractionDigits: digits, maximumFractionDigits: digits }).format(value)
  return i18n().t(`size.${units[unit]}`, { value: formatted })
}
