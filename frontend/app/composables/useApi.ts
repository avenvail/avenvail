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
  sso: boolean
  twoFactor: boolean
  passkeys: number
}

export interface SignInOptions {
  passwordLogin: boolean
  sso: { name: string } | null
}

export interface SignInMethods {
  hasPassword: boolean
  passwordLogin: boolean
  sso: { name: string, linked: boolean } | null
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

export type ImportRunState = 'scanning' | 'ready' | 'running' | 'paused' | 'completed' | 'canceled' | 'failed'

export type ImportAction = 'start' | 'pause' | 'resume' | 'cancel' | 'retry_failed' | 'import_new' | 'report' | 'remove_links' | 'revoke_shares'

export interface ImportCapabilities {
  sources: { kind: string, available: boolean }[]
  roots: string[]
  maxFileBytes: number
}

export interface ImportRunItem {
  id: string
  sourceId: string
  sourceKind: string
  sourceName: string
  state: ImportRunState
  interrupted: boolean
  targetUserId: string
  targetUserName: string | null
  targetFolderName: string | null
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  bytesDone: number
  current: { name: string | null, bytes: number, size: number } | null
  actions: ImportAction[]
}

export interface ImportGroupCount {
  kind: 'file' | 'folder' | 'link'
  plan: 'import' | 'import_privately' | 'reuse' | 'skip'
  state: 'pending' | 'imported' | 'imported_privately' | 'reused' | 'skipped' | 'failed' | 'canceled'
  reason: string | null
  count: number
  bytes: number
}

export interface ImportRunDetail {
  run: ImportRunItem
  groups: ImportGroupCount[]
  bytesPlanned: number
  availableBytes: number | null
  links: ImportLinkSummary
}

export interface ImportLinkSummary {
  sharesPlanned: number
  linksPlanned: number
  linkConflicts: number
  sharesActive: number
  linksActive: number
  visibility: ZiplineVisibility | null
  hostnames: string[]
}

export type ZiplineVisibility = 'links' | 'shares' | 'private'

export interface ZiplineExportSummary {
  exportId: string
  version: string
  filesRoute: string
  urlsRoute: string
  extensionless: boolean
  domains: string[]
  users: { id: string, username: string, files: number, bytes: number, folders: number, urls: number }[]
}

export interface ImportItemRow {
  id: string
  kind: 'file' | 'folder' | 'link'
  key: string
  name: string
  size: number
  plan: ImportGroupCount['plan']
  state: ImportGroupCount['state']
  reason: string | null
  error: string | null
  targetId: string | null
  createsShare: boolean
  linkCount: number
  linkConflicts: number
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
  matches?: SearchMatch[] | null
  automation?: FileAutomationStatus | null
}

export type FileAutomationState = 'running' | 'attention' | 'failed'

export interface FileAutomationStatus {
  state: FileAutomationState
  running: number
  runId: string | null
}

export interface FileRunItem {
  runId: string | null
  workflowId: string | null
  workflowName: string | null
  state: RunState
  createdAt: string
  completedAt: string | null
  errorMessage: string | null
}

export type SearchSource = 'name' | 'tag' | 'field' | 'attachment'

export interface SearchMatch {
  kind: SearchSource
  sourceId: string | null
  sourceName: string | null
  parts: { text: string, hit: boolean }[]
  from?: string | null
  fromName?: string | null
  fromIcon?: string | null
}

export type FieldType = 'text' | 'long-text' | 'number' | 'date' | 'boolean' | 'choice' | 'list' | 'link'

export type FieldValue = string | number | boolean | string[] | null

export interface FieldDefinition {
  id: string
  key: string
  label: string
  type: FieldType
  options: string[]
  showOnShares: boolean
  searchable: boolean
  pluginId: string | null
  fileCount: number
  createdAt: string
}

export interface Provenance {
  source: 'user' | 'api' | 'workflow' | 'import'
  tokenId: string | null
  workflowId: string | null
  workflowName: string | null
  runId: string | null
  stepId: string | null
  at: string
}

export interface FileFieldValue {
  fieldId: string
  key: string
  label: string
  type: FieldType
  value: FieldValue
  provenance: Provenance
}

export type AttachmentKind = 'text' | 'markdown' | 'json'

export interface AttachmentItem {
  id: string
  name: string
  kind: AttachmentKind
  size: number
  contentUrl: string
  createdAt: string
  provenance: Provenance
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
  fields: FileFieldValue[]
  attachments: AttachmentItem[]
  runs: FileRunItem[]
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
  intake: TokenIntake
}

export interface TokenIntake {
  mode: 'automatic' | 'workflow' | 'bypass'
  workflowId: string | null
  waitSeconds: number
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
  state?: 'active' | 'pending'
}

export interface UploadState {
  fileId: string
  state: 'pending' | 'active' | 'quarantined' | 'discarded' | 'deleted'
  runId: string | null
}

export interface InstanceInfo {
  version: string
  baseUrl: string
  uploadUrl: string
  maxUploadBytes: number
  uploadChunkBytes: number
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
export const csrfHeaders = { 'X-Avenvail-Request': '1' } as const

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

export type UploadPhase = 'sending' | 'reconnecting' | 'finishing'

interface UploadSession {
  id: string
  size: number
  offset: number
  chunkSize: number
  state: 'open' | 'completed'
  file: UploadResponse | null
}

interface XhrResult {
  status: number
  body: unknown
}

class RetryableUploadError extends Error {}

const maxFailures = 10

let chunkBytes: Promise<number> | null = null

function resumableChunkBytes(): Promise<number> {
  chunkBytes ??= api<InstanceInfo>('/api/v1/instance').then(i => i.uploadChunkBytes).catch(() => {
    chunkBytes = null
    return 0
  })
  return chunkBytes
}

function uploadError(result: XhrResult): Error {
  const fallback = i18n().t('errors.uploadFailed', { status: result.status })
  return new Error(translateProblem(result.body as Problem | undefined, fallback))
}

function problemCode(result: XhrResult): string | undefined {
  return (result.body as Problem | null)?.code
}

function isRetryable(status: number) {
  return status === 0 || status === 408 || status === 429 || status >= 500
}

function sleep(ms: number) {
  return new Promise(resolve => setTimeout(resolve, ms))
}

function waitOnline() {
  if (navigator.onLine) return Promise.resolve()
  return new Promise<void>(resolve => window.addEventListener('online', () => resolve(), { once: true }))
}

function sessionKey(file: File, folderId: string | null) {
  return `avenvail.upload:${folderId ?? ''}:${file.name}:${file.size}:${file.lastModified}`
}

const sessionIds = new Map<string, string>()

function remembered(key: string): string | null {
  try {
    return localStorage.getItem(key) ?? sessionIds.get(key) ?? null
  }
  catch {
    return sessionIds.get(key) ?? null
  }
}

function remember(key: string, id: string | null) {
  if (id) sessionIds.set(key, id)
  else sessionIds.delete(key)
  try {
    if (id) localStorage.setItem(key, id)
    else localStorage.removeItem(key)
  }
  catch { /* storage unavailable; resuming after a reload is a convenience */ }
}

/**
 * Uploads with progress, returning an abort function alongside the result promise. Files larger than
 * one chunk use a resumable upload session (docs/uploads.md) that survives dropped connections and,
 * when the same file is added again, page reloads. XHR is used because fetch() cannot report upload progress.
 */
export function uploadFile(file: File, onProgress: (fraction: number) => void, folderId: string | null = null, onPhase: (phase: UploadPhase) => void = () => {}) {
  let current: XMLHttpRequest | null = null
  let aborted = false
  let sessionUrl: string | null = null

  function send(method: string, url: string, body: XMLHttpRequestBodyInit | null = null, headers: Record<string, string> = {}, progress?: (loaded: number) => void) {
    return new Promise<XhrResult>((resolve, reject) => {
      if (aborted) return reject(new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError'))
      const xhr = new XMLHttpRequest()
      current = xhr
      xhr.open(method, url)
      for (const [name, value] of Object.entries({ ...csrfHeaders, ...headers })) xhr.setRequestHeader(name, value)
      if (progress) xhr.upload.onprogress = e => progress(e.loaded)
      xhr.onload = () => {
        let parsed: unknown = null
        try {
          parsed = xhr.responseText ? JSON.parse(xhr.responseText) : null
        }
        catch { /* non-JSON body */ }
        resolve({ status: xhr.status, body: parsed })
      }
      xhr.onerror = () => resolve({ status: 0, body: null })
      xhr.onabort = () => reject(new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError'))
      xhr.send(body)
    })
  }

  async function simple(): Promise<UploadResponse> {
    const body = new FormData()
    body.append('file', file)
    const url = folderId ? `/api/v1/uploads?folderId=${encodeURIComponent(folderId)}` : '/api/v1/uploads'
    const result = await send('POST', url, body, {}, loaded => onProgress(file.size ? Math.min(loaded / file.size, 1) : 1))
    if (result.status >= 200 && result.status < 300) return result.body as UploadResponse
    if (result.status === 0) throw new Error(i18n().t('errors.uploadNetwork'))
    throw uploadError(result)
  }

  async function open(key: string): Promise<UploadSession> {
    const known = remembered(key)
    if (known) {
      const existing = await send('GET', `/api/v1/upload-sessions/${known}`)
      if (existing.status === 200) return existing.body as UploadSession
      if (isRetryable(existing.status)) throw new RetryableUploadError()
      remember(key, null)
    }
    const created = await send('POST', '/api/v1/upload-sessions', JSON.stringify({ name: file.name, size: file.size, folderId }), { 'Content-Type': 'application/json' })
    if (created.status === 201) {
      const session = created.body as UploadSession
      remember(key, session.id)
      return session
    }
    if (isRetryable(created.status)) throw new RetryableUploadError()
    throw uploadError(created)
  }

  async function resumable(): Promise<UploadResponse> {
    const key = sessionKey(file, folderId)
    let session: UploadSession | null = null
    let sync = false
    let failures = 0
    const done = (response: UploadResponse) => {
      remember(key, null)
      sessionUrl = null
      onProgress(1)
      return response
    }
    const gone = (result: XhrResult) => {
      remember(key, null)
      sessionUrl = null
      return result.status === 404 ? new Error(i18n().t('errors.uploadExpired')) : uploadError(result)
    }

    while (true) {
      try {
        if (!session) {
          session = await open(key)
          sessionUrl = `/api/v1/upload-sessions/${session.id}`
        }
        const url = `/api/v1/upload-sessions/${session.id}`
        if (sync) {
          const latest = await send('GET', url)
          if (isRetryable(latest.status)) throw new RetryableUploadError()
          if (latest.status !== 200) throw gone(latest)
          session = latest.body as UploadSession
          sync = false
        }
        if (session.state === 'completed' && session.file) return done(session.file)

        while (session.offset < file.size) {
          onPhase('sending')
          const offset = session.offset
          const end = Math.min(offset + session.chunkSize, file.size)
          onProgress(offset / file.size)
          const result = await send('PATCH', url, file.slice(offset, end), { 'Upload-Offset': String(offset), 'Content-Type': 'application/offset+octet-stream' },
            loaded => onProgress(Math.min(offset + loaded, end) / file.size))
          if (result.status === 200) {
            session = result.body as UploadSession
            failures = 0
            continue
          }
          if (isRetryable(result.status)) throw new RetryableUploadError()
          if (result.status === 409 && ['upload_offset_mismatch', 'upload_busy', 'upload_session_completed'].includes(problemCode(result) ?? '')) {
            if (problemCode(result) === 'upload_busy') await sleep(2000)
            sync = true
            break
          }
          throw gone(result)
        }
        if (sync) continue

        onPhase('finishing')
        onProgress(1)
        const result = await send('POST', `${url}/complete`)
        if (result.status === 200 || result.status === 201) return done(result.body as UploadResponse)
        if (isRetryable(result.status)) throw new RetryableUploadError()
        if (result.status === 409 && ['upload_busy', 'upload_incomplete'].includes(problemCode(result) ?? '')) {
          if (problemCode(result) === 'upload_busy') await sleep(2000)
          sync = true
          continue
        }
        throw gone(result)
      }
      catch (e) {
        if (!(e instanceof RetryableUploadError)) throw e
        if (++failures > maxFailures) throw new Error(i18n().t('errors.uploadNetwork'))
        onPhase('reconnecting')
        await waitOnline()
        await sleep(Math.min(1000 * 2 ** (failures - 1), 15_000))
        if (aborted) throw new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError')
        sync = session !== null
      }
    }
  }

  const result = (async () => {
    const chunk = file.size > 0 ? await resumableChunkBytes() : 0
    return chunk > 0 && file.size > chunk ? resumable() : simple()
  })()

  function abort() {
    aborted = true
    current?.abort()
    if (sessionUrl) {
      remember(sessionKey(file, folderId), null)
      api(sessionUrl, { method: 'DELETE' }).catch(() => {})
    }
  }

  return { result, abort }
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

/** Such as "3 hours ago", for times that matter mostly by how recent they are. */
export function formatRelative(iso: string): string {
  const seconds = (new Date(iso).getTime() - Date.now()) / 1000
  const units: [Intl.RelativeTimeFormatUnit, number][] = [['year', 31_536_000], ['month', 2_592_000], ['day', 86_400], ['hour', 3600], ['minute', 60]]
  const format = new Intl.RelativeTimeFormat(formatLocale(), { numeric: 'auto' })
  for (const [unit, size] of units) {
    if (Math.abs(seconds) >= size) return format.format(Math.round(seconds / size), unit)
  }
  return format.format(0, 'minute')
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
