import { getLocalTimeZone } from '@internationalized/date'
import type * as Api from '~/api/generated'
import { expiryInstant, expiryInvalid } from './expiry'
import type { LinkState } from './status'

export function shortLinkState(l: Pick<Api.ShortLinkItem, 'active' | 'revokedAt'>): LinkState {
	if (l.revokedAt) return 'revoked'
	return l.active ? 'active' : 'expired'
}

export interface ShortLinkForm {
	url: string
	code: string
	/** Hours from now; 0 never expires; {@link customExpiry} reads {@link expiresAt} instead. */
	expiryHours: number
	expiresAt: string
}

export function shortLinkForm(url = ''): ShortLinkForm {
	return { url, code: '', expiryHours: 0, expiresAt: '' }
}

const codePattern = /^[A-Z0-9][\w-]{2,63}$/i

export type ShortLinkFormError = 'urlInvalid' | 'codeInvalid' | 'expiryInvalid'

/** Adds https:// to an address typed without a scheme, such as example.com/page. */
export function shortLinkTarget(value: string) {
	const trimmed = value.trim()
	return /^[a-z][a-z0-9+.-]*:/i.test(trimmed) ? trimmed : `https://${trimmed}`
}

export function shortLinkFormError(form: ShortLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): ShortLinkFormError | null {
	if (!form.url.trim()) return 'urlInvalid'
	try {
		const url = new URL(shortLinkTarget(form.url))
		if ((url.protocol !== 'http:' && url.protocol !== 'https:') || !url.hostname || url.username || url.password) return 'urlInvalid'
	}
	catch {
		return 'urlInvalid'
	}
	if (form.code.trim() && !codePattern.test(form.code.trim())) return 'codeInvalid'
	if (expiryInvalid(form.expiryHours, form.expiresAt, now, timeZone)) return 'expiryInvalid'
	return null
}

export function shortLinkBody(form: ShortLinkForm, now = Date.now(), timeZone = getLocalTimeZone()): Api.CreateShortLinkRequest {
	return {
		url: shortLinkTarget(form.url),
		code: form.code.trim() || null,
		expiresAt: expiryInstant(form.expiryHours, form.expiresAt, now, timeZone),
	}
}
