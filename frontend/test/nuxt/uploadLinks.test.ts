import { describe, expect, it } from 'vitest'

describe('uploadLinkState', () => {
	const base = { active: true, revokedAt: null, maxFiles: null, maxTotalBytes: null, files: 0, arriving: 0, bytes: 0 }
	it('names why a request stopped accepting files', () => {
		expect(uploadLinkState(base)).toBe('active')
		expect(uploadLinkState({ ...base, active: false })).toBe('expired')
		expect(uploadLinkState({ ...base, active: false, revokedAt: '2026-01-01T00:00:00Z' })).toBe('revoked')
		expect(uploadLinkState({ ...base, active: false, maxFiles: 3, files: 3 })).toBe('used')
		expect(uploadLinkState({ ...base, active: false, maxFiles: 3, files: 2, arriving: 1 })).toBe('used')
		expect(uploadLinkState({ ...base, active: false, maxTotalBytes: 10, files: 1, bytes: 10 })).toBe('used')
	})
})

describe('upload link form', () => {
	it('needs a title and sensible limits', () => {
		expect(uploadLinkFormError(uploadLinkForm())).toBe('titleRequired')
		const form = { ...uploadLinkForm(), title: 'Photos' }
		expect(uploadLinkFormError(form)).toBeNull()
		expect(uploadLinkFormError({ ...form, maxFiles: 0 })).toBe('filesInvalid')
		expect(uploadLinkFormError({ ...form, maxFiles: 2.5 })).toBe('filesInvalid')
		expect(uploadLinkFormError({ ...form, maxSizeMiB: 0 })).toBe('sizeInvalid')
		expect(uploadLinkFormError({ ...form, maxTotalMiB: 0 })).toBe('totalInvalid')
	})

	it('builds the request with only the limits that were filled in', () => {
		const now = Date.UTC(2026, 0, 1)
		expect(uploadLinkBody({ ...uploadLinkForm(), title: ' Photos ', message: '  ' }, now)).toEqual({
			title: 'Photos', message: null, folderId: null, expiresAt: '2026-01-08T00:00:00.000Z', maxFiles: null, maxFileBytes: null, maxTotalBytes: null, fileTypes: null,
		})
		expect(uploadLinkBody({ ...uploadLinkForm(), title: 'Docs', expiryHours: 0, folderId: 'f1', maxFiles: 5, maxSizeMiB: 2.5, maxTotalMiB: 1024 }, now)).toEqual({
			title: 'Docs', message: null, folderId: 'f1', expiresAt: null, maxFiles: 5, maxFileBytes: 2621440, maxTotalBytes: 1073741824, fileTypes: null,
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

	it('sends file types only when some are chosen', () => {
		const form = { ...uploadLinkForm(), title: 'Photos' }
		expect(uploadLinkBody(form, now).fileTypes).toBeNull()
		expect(uploadLinkBody({ ...form, fileTypes: ['image'] }, now).fileTypes).toEqual(['image'])
	})
})
