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
	expiryHours: number
	limitFiles: boolean
	maxFiles: number | null
	limitSize: boolean
	maxSizeMiB: number | null
}

export function uploadLinkForm(): UploadLinkForm {
	return { title: '', message: '', folderId: null, expiryHours: 24 * 7, limitFiles: false, maxFiles: 10, limitSize: false, maxSizeMiB: 100 }
}

export function uploadLinkFormError(form: UploadLinkForm): 'titleRequired' | 'filesInvalid' | 'sizeInvalid' | null {
	if (!form.title.trim()) return 'titleRequired'
	if (form.limitFiles && (!form.maxFiles || form.maxFiles < 1 || !Number.isInteger(form.maxFiles))) return 'filesInvalid'
	if (form.limitSize && (!form.maxSizeMiB || form.maxSizeMiB <= 0)) return 'sizeInvalid'
	return null
}

export function uploadLinkBody(form: UploadLinkForm, now = Date.now()): Api.CreateUploadLinkRequest {
	return {
		title: form.title.trim(),
		message: form.message.trim() || null,
		folderId: form.folderId,
		expiresAt: form.expiryHours ? new Date(now + form.expiryHours * 3600_000).toISOString() : null,
		maxFiles: form.limitFiles ? form.maxFiles : null,
		maxFileBytes: form.limitSize && form.maxSizeMiB ? Math.round(form.maxSizeMiB * 1024 * 1024) : null,
	}
}
