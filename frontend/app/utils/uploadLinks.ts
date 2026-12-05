import { getLocalTimeZone } from '@internationalized/date'
import type * as Api from '~/api/generated'
import type { ShareState } from './shares'

export function uploadLinkState(l: Pick<Api.UploadLinkItem, 'active' | 'revokedAt' | 'maxFiles' | 'files' | 'arriving'>): ShareState {
	if (l.revokedAt) return 'revoked'
	if (l.maxFiles != null && l.files + l.arriving >= l.maxFiles) return 'used'
	return l.active ? 'active' : 'expired'
}

export interface UploadLinkForm {
	title: string
	message: string
	folderId: string | null
	/** Hours from now; 0 never expires; {@link customExpiry} reads {@link expiresAt} instead. */
	expiryHours: number
	expiresAt: string
	limitFiles: boolean
	maxFiles: number | null
	limitSize: boolean
	maxSizeMiB: number | null
	limitTypes: boolean
	fileTypes: string[]
}

export function uploadLinkForm(): UploadLinkForm {
	return {
		title: '', message: '', folderId: null, expiryHours: 24 * 7, expiresAt: '',
		limitFiles: false, maxFiles: 10, limitSize: false, maxSizeMiB: 100, limitTypes: false, fileTypes: [],
	}
}

export type UploadLinkFormError = 'titleRequired' | 'expiryInvalid' | 'filesInvalid' | 'sizeInvalid' | 'typesRequired'

export function uploadLinkFormError(form: UploadLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): UploadLinkFormError | null {
	if (!form.title.trim()) return 'titleRequired'
	if (expiryInvalid(form.expiryHours, form.expiresAt, now, timeZone)) return 'expiryInvalid'
	if (form.limitFiles && (!form.maxFiles || form.maxFiles < 1 || !Number.isInteger(form.maxFiles))) return 'filesInvalid'
	if (form.limitSize && (!form.maxSizeMiB || form.maxSizeMiB <= 0)) return 'sizeInvalid'
	if (form.limitTypes && !form.fileTypes.length) return 'typesRequired'
	return null
}

export function uploadLinkBody(form: UploadLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): Api.CreateUploadLinkRequest {
	return {
		title: form.title.trim(),
		message: form.message.trim() || null,
		folderId: form.folderId,
		expiresAt: expiryInstant(form.expiryHours, form.expiresAt, now, timeZone),
		maxFiles: form.limitFiles ? form.maxFiles : null,
		maxFileBytes: form.limitSize && form.maxSizeMiB ? Math.round(form.maxSizeMiB * 1024 * 1024) : null,
		fileTypes: form.limitTypes ? form.fileTypes : null,
	}
}
