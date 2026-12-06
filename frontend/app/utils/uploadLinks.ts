import { getLocalTimeZone } from '@internationalized/date'
import type * as Api from '~/api/generated'
import type { ShareState } from './shares'

export function uploadLinkState(l: Pick<Api.UploadLinkItem, 'active' | 'revokedAt' | 'maxFiles' | 'maxTotalBytes' | 'files' | 'arriving' | 'bytes'>): ShareState {
	if (l.revokedAt) return 'revoked'
	if (l.maxFiles != null && l.files + l.arriving >= l.maxFiles) return 'used'
	if (l.maxTotalBytes != null && l.bytes >= l.maxTotalBytes) return 'used'
	return l.active ? 'active' : 'expired'
}

export interface UploadLinkForm {
	title: string
	message: string
	folderId: string | null
	/** Hours from now; 0 never expires; {@link customExpiry} reads {@link expiresAt} instead. */
	expiryHours: number
	expiresAt: string
	/** Empty means no limit, for all the restrictions. */
	maxFiles: number | null
	maxSizeMiB: number | null
	maxTotalMiB: number | null
	fileTypes: string[]
}

export function uploadLinkForm(): UploadLinkForm {
	return {
		title: '', message: '', folderId: null, expiryHours: 24 * 7, expiresAt: '',
		maxFiles: null, maxSizeMiB: null, maxTotalMiB: null, fileTypes: [],
	}
}

export type UploadLinkFormError = 'titleRequired' | 'expiryInvalid' | 'filesInvalid' | 'sizeInvalid' | 'totalInvalid'

export function uploadLinkFormError(form: UploadLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): UploadLinkFormError | null {
	if (!form.title.trim()) return 'titleRequired'
	if (expiryInvalid(form.expiryHours, form.expiresAt, now, timeZone)) return 'expiryInvalid'
	if (form.maxFiles != null && (form.maxFiles < 1 || !Number.isInteger(form.maxFiles))) return 'filesInvalid'
	if (form.maxSizeMiB != null && form.maxSizeMiB <= 0) return 'sizeInvalid'
	if (form.maxTotalMiB != null && form.maxTotalMiB <= 0) return 'totalInvalid'
	return null
}

export function uploadLinkBody(form: UploadLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): Api.CreateUploadLinkRequest {
	return {
		title: form.title.trim(),
		message: form.message.trim() || null,
		folderId: form.folderId,
		expiresAt: expiryInstant(form.expiryHours, form.expiresAt, now, timeZone),
		maxFiles: form.maxFiles,
		maxFileBytes: form.maxSizeMiB ? Math.round(form.maxSizeMiB * 1024 * 1024) : null,
		maxTotalBytes: form.maxTotalMiB ? Math.round(form.maxTotalMiB * 1024 * 1024) : null,
		fileTypes: form.fileTypes.length ? form.fileTypes : null,
	}
}
