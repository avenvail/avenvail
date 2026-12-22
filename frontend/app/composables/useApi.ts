import { fromDate } from '@internationalized/date'
import { accountHeaders, csrfHeaders, handleResponseError, isAccountChanged } from '~/api/client'
import * as Api from '~/api/generated'
import { formatLocaleFor } from '~~/i18n/locales'

/** Replaces properties the API describes loosely, such as JSON values, with the shape the app relies on. */
export type Refine<T, U extends { [K in keyof U]: K extends keyof T ? unknown : never }> = Omit<T, keyof U> & U

export type Me = Api.Me
export type UserAccount = Api.UserItem
export type SignInOptions = Api.SignInOptions
export type SignInMethods = Api.SignInMethods

export type JobItem = Api.JobItem
export type JobState = JobItem['state']
export type RecurringJobItem = Api.RecurringItem
export type JobOverview = Api.Overview

export type ImportCapabilities = Api.Capabilities
export type ImportRunItem = Api.ImportRunItem
export type ImportRunState = ImportRunItem['state']
export type ImportAction = ImportRunItem['actions'][number]
export type ImportGroupCount = Api.GroupCount
export type ImportRunDetail = Api.ImportRunDetail
export type ImportLinkSummary = Api.LinkSummary
export type ImportItemRow = Api.ItemRow
export type ImportVisibility = Api.ZiplineRequest['visibility']
export type ZiplineExportSummary = Api.ZiplineExportSummary
export type XBackBoneDatabaseSummary = Api.XBackBoneDatabaseSummary
export type XBackBoneDatabaseRequest = Api.XBackBoneDatabaseRequest

export type SetupLink = Api.SetupLinkResult

export type TagRef = Api.TagRef
export type Tag = Api.TagItem

export type FileItem = Api.FileListItem
export type FilePage = Api.FileListPage
export type FileAutomationStatus = Api.FileAutomationStatus
export type FileAutomationState = FileAutomationStatus['state']
export type FileRunItem = Api.FileRunItem
export type ProcessingRun = Api.ProcessingItem
export type SearchMatch = Api.SearchMatch
export type SearchSource = SearchMatch['kind']

export type FieldDefinition = Api.FieldItem
export type FieldType = FieldDefinition['type']
export type FieldValue = string | number | boolean | string[] | null
export type Provenance = Api.ProvenanceItem
export type FileFieldValue = Refine<Api.FileFieldItem, { value: FieldValue }>
export type FileDetail = Refine<Api.FileDetail, { fields: FileFieldValue[] }>
export type AttachmentItem = Api.AttachmentItem
export type AttachmentKind = AttachmentItem['kind']

export type Share = Api.ShareItem
export type SharedLink = Api.ShareListItem
export type SharedLinkPage = Api.ShareListPage
export type UploadLink = Api.UploadLinkItem
export type ShortLink = Api.ShortLinkItem

export type Folder = Api.FolderItem

export type ApiToken = Api.TokenItem
export type TokenIntake = Api.TokenIntake
export type CreatedToken = Api.CreatedToken
export type AssistantStatus = Api.AssistantStatus
export type AssistantToken = Api.AssistantTokenItem
export type CreatedAssistantToken = Api.CreatedAssistantToken

export type UploadResponse = Api.UploadResponse
export type UploadState = Api.UploadState

export type InstanceInfo = Api.InstanceInfo
export type StorageTestResult = Api.StorageTestResult

export type TrashItem = Api.TrashItem
export type TrashPage = Api.TrashPage

export interface Problem {
	status: number
	code?: string
	args?: Record<string, unknown>
	detail?: string
	traceId?: string
}

function i18n() {
	return useNuxtApp().$i18n
}

/** Translates a problem by its code; `detail` (always English) is only the fallback for codes the UI does not know. */
export function translateProblem(problem: Partial<Problem> | undefined, fallback: string = i18n().t('errors.generic')): string {
	const key = `apiErrors.${problem?.code}`
	if (problem?.code && i18n().te(key, 'en')) {
		const args: Record<string, unknown> = { ...problem.args }
		if (typeof args.maxBytes === 'number') args.limit = formatBytes(args.maxBytes)
		return typeof args.count === 'number' ? i18n().t(key, args, args.count) : i18n().t(key, args)
	}
	return problem?.detail ?? fallback
}

export function problemMessage(error: unknown): string {
	return translateProblem((error as { data?: Problem })?.data)
}

export type UploadPhase = 'sending' | 'reconnecting' | 'finishing'

type UploadSession = Api.UploadSessionResponse

interface XhrResult {
	status: number
	body: unknown
}

class RetryableUploadError extends Error {}

const maxFailures = 10

let chunkBytes: Promise<number> | null = null

function resumableChunkBytes(): Promise<number> {
	chunkBytes ??= Api.getInstance().then(r => r.data.uploadChunkBytes).catch(() => {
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

/** Where a resumable upload's session id is remembered. Pastes and ordinary uploads never share one. */
export function uploadSessionKey(file: File, folderId: string | null, origin: UploadOrigin | null) {
	return `avenvail.upload:${origin ? `${origin}:` : ''}${folderId ?? ''}:${file.name}:${file.size}:${file.lastModified}`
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

/** How a file was made, when workflows care: pastes start Paste saved workflows. */
export type UploadOrigin = 'paste'

/**
 * Uploads with progress, returning an abort function alongside the result promise. Files larger than
 * one chunk use a resumable upload session (docs/uploads.md) that survives dropped connections and,
 * when the same file is added again, page reloads. XHR is used because fetch() cannot report upload progress.
 */
export function uploadFile(file: File, onProgress: (fraction: number) => void, folderId: string | null = null, onPhase: (phase: UploadPhase) => void = () => {}, origin: UploadOrigin | null = null) {
	let current: XMLHttpRequest | null = null
	let aborted = false
	let sessionId: string | null = null

	function send(method: string, url: string, body: XMLHttpRequestBodyInit | null = null, headers: Record<string, string> = {}, progress?: (loaded: number) => void) {
		return new Promise<XhrResult>((resolve, reject) => {
			if (aborted) return reject(new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError'))
			const xhr = new XMLHttpRequest()
			current = xhr
			xhr.open(method, url)
			for (const [name, value] of Object.entries({ ...csrfHeaders, ...accountHeaders(), ...headers })) xhr.setRequestHeader(name, value)
			if (progress) xhr.upload.onprogress = e => progress(e.loaded)
			xhr.onload = () => {
				let parsed: unknown = null
				try {
					parsed = xhr.responseText ? JSON.parse(xhr.responseText) : null
				}
				catch { /* non-JSON body */ }
				const result = { status: xhr.status, body: parsed }
				if (isAccountChanged({ status: xhr.status, _data: parsed })) {
					void handleResponseError({ status: xhr.status, _data: parsed })
					return reject(uploadError(result))
				}
				resolve(result)
			}
			xhr.onerror = () => resolve({ status: 0, body: null })
			xhr.onabort = () => reject(new DOMException(i18n().t('errors.uploadCanceled'), 'AbortError'))
			xhr.send(body)
		})
	}

	async function simple(): Promise<UploadResponse> {
		const body = new FormData()
		body.append('file', file)
		const query = new URLSearchParams()
		if (folderId) query.set('folderId', folderId)
		if (origin) query.set('origin', origin)
		const url = query.size ? `/api/v1/uploads?${query}` : '/api/v1/uploads'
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
		const created = await send('POST', '/api/v1/upload-sessions', JSON.stringify({ name: file.name, size: file.size, folderId, origin }), { 'Content-Type': 'application/json' })
		if (created.status === 201) {
			const session = created.body as UploadSession
			remember(key, session.id)
			return session
		}
		if (isRetryable(created.status)) throw new RetryableUploadError()
		throw uploadError(created)
	}

	async function resumable(): Promise<UploadResponse> {
		const key = uploadSessionKey(file, folderId, origin)
		let session: UploadSession | null = null
		let sync = false
		let failures = 0
		const done = (response: UploadResponse) => {
			remember(key, null)
			sessionId = null
			onProgress(1)
			return response
		}
		const gone = (result: XhrResult) => {
			remember(key, null)
			sessionId = null
			return result.status === 404 ? new Error(i18n().t('errors.uploadExpired')) : uploadError(result)
		}

		while (true) {
			try {
				if (!session) {
					session = await open(key)
					sessionId = session.id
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
				if (++failures > maxFailures) throw new Error(i18n().t('errors.uploadNetwork'), { cause: e })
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
		if (sessionId) {
			remember(uploadSessionKey(file, folderId, origin), null)
			Api.cancelUploadSession({ path: { id: sessionId } }).catch(() => {})
		}
	}

	return { result, abort }
}

/** The locale for dates and numbers: the UI language, or the browser's regional variant of it (en-GB dates for en). */
export function formatLocale(): string {
	return formatLocaleFor(i18n().locale.value, navigator.languages)
}

export function formatDate(iso: string | null): string {
	return iso ? new Date(iso).toLocaleString(formatLocale(), { dateStyle: 'medium', timeStyle: 'short', timeZone: accountTimeZone() }) : i18n().t('common.never')
}

export function formatDateOnly(iso: string): string {
	return new Date(iso).toLocaleDateString(formatLocale(), { dateStyle: 'medium', timeZone: accountTimeZone() })
}

/** The time for an instant within a day of now, else the date, for tight rows. */
export function formatCompactDate(iso: string, now = Date.now()): string {
	const date = new Date(iso)
	const soon = Math.abs(date.getTime() - now) < 86_400_000
	return soon ? date.toLocaleTimeString(formatLocale(), { timeStyle: 'short', timeZone: accountTimeZone() }) : formatDateOnly(iso)
}

/** "in 2 hours" within a day of now, else a short date, with the year only when it isn't this year. */
export function formatNearDate(iso: string, now = Date.now()): string {
	const date = new Date(iso)
	if (Math.abs(date.getTime() - now) < 86_400_000) return formatRelative(iso, now)
	const timeZone = accountTimeZone()
	const sameYear = fromDate(date, timeZone).year === fromDate(new Date(now), timeZone).year
	return sameYear ? date.toLocaleDateString(formatLocale(), { month: 'short', day: 'numeric', timeZone }) : formatDateOnly(iso)
}

/** Such as "3 hours ago", for times that matter mostly by how recent they are. */
export function formatRelative(iso: string, now = Date.now()): string {
	const seconds = (new Date(iso).getTime() - now) / 1000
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

/** "Today", "Yesterday" or the date, for an instant or a date-only value such as "2026-12-04". */
export function formatDay(value: string): string {
	const days = daysAgo(value, accountTimeZone())
	if (days === 0) return i18n().t('common.today')
	if (days === 1) return i18n().t('common.yesterday')
	return formatCalendarDate(value)
}

function formatCalendarDate(value: string): string {
	const date = calendarDate(value, accountTimeZone())
	return date ? date.toDate('UTC').toLocaleDateString(formatLocale(), { dateStyle: 'medium', timeZone: 'UTC' }) : value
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
