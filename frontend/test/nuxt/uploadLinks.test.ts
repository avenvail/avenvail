import { describe, expect, it } from 'vitest'

describe('uploadLinkState', () => {
	const base = { active: true, revokedAt: null, maxFiles: null, files: 0, arriving: 0 }
	it('names why a request stopped accepting files', () => {
		expect(uploadLinkState(base)).toBe('active')
		expect(uploadLinkState({ ...base, active: false })).toBe('expired')
		expect(uploadLinkState({ ...base, active: false, revokedAt: '2026-01-01T00:00:00Z' })).toBe('revoked')
		expect(uploadLinkState({ ...base, active: false, maxFiles: 3, files: 3 })).toBe('used')
		expect(uploadLinkState({ ...base, active: false, maxFiles: 3, files: 2, arriving: 1 })).toBe('used')
	})
})

describe('upload link form', () => {
	it('needs a title and sensible limits', () => {
		expect(uploadLinkFormError(uploadLinkForm())).toBe('titleRequired')
		const form = { ...uploadLinkForm(), title: 'Photos' }
		expect(uploadLinkFormError(form)).toBeNull()
		expect(uploadLinkFormError({ ...form, limitFiles: true, maxFiles: 0 })).toBe('filesInvalid')
		expect(uploadLinkFormError({ ...form, limitSize: true, maxSizeMiB: null })).toBe('sizeInvalid')
	})

	it('builds the request with only the limits that were turned on', () => {
		const now = Date.UTC(2026, 0, 1)
		expect(uploadLinkBody({ ...uploadLinkForm(), title: ' Photos ', message: '  ' }, now)).toEqual({
			title: 'Photos', message: null, folderId: null, expiresAt: '2026-01-08T00:00:00.000Z', maxFiles: null, maxFileBytes: null, fileTypes: null,
		})
		expect(uploadLinkBody({ ...uploadLinkForm(), title: 'Docs', expiryHours: 0, folderId: 'f1', limitFiles: true, maxFiles: 5, limitSize: true, maxSizeMiB: 2.5 }, now)).toEqual({
			title: 'Docs', message: null, folderId: 'f1', expiresAt: null, maxFiles: 5, maxFileBytes: 2621440, fileTypes: null,
		})
	})
})

describe('upload link options', () => {
	const now = Date.UTC(2026, 0, 1, 12)

	it('closes at a chosen date and time in the browser\'s time zone', () => {
		const form = { ...uploadLinkForm(), title: 'Photos', expiryHours: customExpiry, expiresAt: '2026-01-05T09:30' }
		expect(uploadLinkFormError(form, now, 'America/Chicago')).toBeNull()
		expect(uploadLinkBody(form, now, 'America/Chicago').expiresAt).toBe('2026-01-05T15:30:00.000Z')
		expect(uploadLinkFormError({ ...form, expiresAt: '' }, now, 'UTC')).toBe('expiryInvalid')
		expect(uploadLinkFormError({ ...form, expiresAt: '2026-01-01T11:00' }, now, 'UTC')).toBe('expiryInvalid')
	})

	it('sends file types only when the limit is on, and needs one when it is', () => {
		const form = { ...uploadLinkForm(), title: 'Photos', fileTypes: ['image'] }
		expect(uploadLinkBody(form, now).fileTypes).toBeNull()
		expect(uploadLinkBody({ ...form, limitTypes: true }, now).fileTypes).toEqual(['image'])
		expect(uploadLinkFormError({ ...form, limitTypes: true, fileTypes: [] }, now)).toBe('typesRequired')
	})
})
