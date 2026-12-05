import type * as Api from '~/api/generated'
import { linkStatus, type LinkState, type StatusStyle } from './status'

export type ShareState = LinkState | 'used'

export const shareStatus: Record<ShareState, StatusStyle> = {
	...linkStatus,
	used: { color: 'neutral', icon: 'i-lucide-download' },
}

type ShareLike = Pick<Api.ShareItem, 'active' | 'revokedAt' | 'maxDownloads' | 'downloads'>

export function shareState(s: ShareLike): ShareState {
	if (s.revokedAt) return 'revoked'
	if (s.maxDownloads != null && s.downloads >= s.maxDownloads) return 'used'
	return s.active ? 'active' : 'expired'
}

export interface ShareProtectionForm {
	requirePassword: boolean
	password: string
	limitDownloads: boolean
	maxDownloads: number | null
}

export function protectionForm(share?: Pick<Api.ShareItem, 'hasPassword' | 'maxDownloads'> | null): ShareProtectionForm {
	return {
		requirePassword: !!share?.hasPassword,
		password: '',
		limitDownloads: share?.maxDownloads != null,
		maxDownloads: share?.maxDownloads ?? 1,
	}
}

export function protectionFormError(form: ShareProtectionForm, hasPassword = false): 'passwordRequired' | 'limitInvalid' | null {
	if (form.requirePassword && !hasPassword && !form.password) return 'passwordRequired'
	if (form.limitDownloads && (!form.maxDownloads || form.maxDownloads < 1 || !Number.isInteger(form.maxDownloads))) return 'limitInvalid'
	return null
}

export function createProtection(form: ShareProtectionForm): Pick<Api.CreateShareRequest, 'password' | 'maxDownloads'> {
	return {
		password: form.requirePassword && form.password ? form.password : null,
		maxDownloads: form.limitDownloads ? form.maxDownloads : null,
	}
}

/** Only what changed, so an untouched password is kept. */
export function protectionChanges(share: Pick<Api.ShareItem, 'hasPassword' | 'maxDownloads'>, form: ShareProtectionForm): Api.UpdateShareRequest {
	const changes: Api.UpdateShareRequest = {}
	if (form.requirePassword && form.password) changes.password = form.password
	else if (!form.requirePassword && share.hasPassword) changes.removePassword = true
	if (form.limitDownloads && form.maxDownloads !== share.maxDownloads) changes.maxDownloads = form.maxDownloads
	else if (!form.limitDownloads && share.maxDownloads != null) changes.removeDownloadLimit = true
	return changes
}

/** "/s/G7qZwI6z…", enough of a link to tell it apart from the file's other links. */
export function shortLink(url: string, length = 8): string {
	const path = url.startsWith('/') ? url : new URL(url).pathname
	const match = /^(.*\/s\/)([^/]+)/.exec(path)
	if (!match) return path
	const [, prefix, token] = match
	return token!.length > length ? `${prefix}${token!.slice(0, length)}…` : `${prefix}${token}`
}

/** A link name to send: trimmed, null when blank. */
export function linkName(name: string): string | null {
	return name.trim() || null
}

/** The name change for an update, or nothing when the name is unchanged; an empty string clears it. */
export function nameChange(share: Pick<Api.ShareItem, 'name'>, name: string): Pick<Api.UpdateShareRequest, 'name'> {
	const next = linkName(name)
	return next === (share.name ?? null) ? {} : { name: next ?? '' }
}
