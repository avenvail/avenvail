import { describe, expect, it } from 'vitest'

const base = { active: true, revokedAt: null, maxDownloads: null, downloads: 0, hasPassword: false }

describe('shareState', () => {
	it('names why a link stopped working', () => {
		expect(shareState(base)).toBe('active')
		expect(shareState({ ...base, active: false })).toBe('expired')
		expect(shareState({ ...base, active: false, revokedAt: '2026-01-01T00:00:00Z' })).toBe('revoked')
		expect(shareState({ ...base, active: false, maxDownloads: 2, downloads: 2 })).toBe('used')
		expect(shareState({ ...base, maxDownloads: 2, downloads: 1 })).toBe('active')
		expect(shareState({ ...base, active: false, empty: true })).toBe('empty')
		expect(shareState({ ...base, active: false, empty: true, revokedAt: '2026-01-01T00:00:00Z' })).toBe('revoked')
	})
})

describe('share protection form', () => {
	it('starts from the link it edits', () => {
		expect(protectionForm()).toEqual({ requirePassword: false, password: '', limitDownloads: false, maxDownloads: 1 })
		expect(protectionForm({ hasPassword: true, maxDownloads: 5 })).toEqual({ requirePassword: true, password: '', limitDownloads: true, maxDownloads: 5 })
	})

	it('needs a password for a new one and a whole limit', () => {
		expect(protectionFormError({ ...protectionForm(), requirePassword: true })).toBe('passwordRequired')
		expect(protectionFormError({ ...protectionForm(), requirePassword: true }, true)).toBeNull()
		expect(protectionFormError({ ...protectionForm(), limitDownloads: true, maxDownloads: 0 })).toBe('limitInvalid')
		expect(protectionFormError({ ...protectionForm(), limitDownloads: true, maxDownloads: 1.5 })).toBe('limitInvalid')
		expect(protectionFormError({ ...protectionForm(), limitDownloads: true, maxDownloads: 3 })).toBeNull()
	})

	it('creates a link with only the protection that was chosen', () => {
		expect(createProtection(protectionForm())).toEqual({ password: null, maxDownloads: null })
		expect(createProtection({ requirePassword: true, password: 'pw', limitDownloads: true, maxDownloads: 3 })).toEqual({ password: 'pw', maxDownloads: 3 })
		expect(createProtection({ requirePassword: false, password: 'typed then unticked', limitDownloads: false, maxDownloads: 3 })).toEqual({ password: null, maxDownloads: null })
	})

	it('sends only what changed', () => {
		const locked = { hasPassword: true, maxDownloads: 5 }
		expect(protectionChanges(locked, protectionForm(locked))).toEqual({})
		expect(protectionChanges(locked, { ...protectionForm(locked), password: 'new' })).toEqual({ password: 'new' })
		expect(protectionChanges(locked, { ...protectionForm(locked), requirePassword: false, limitDownloads: false })).toEqual({ removePassword: true, removeDownloadLimit: true })
		expect(protectionChanges({ hasPassword: false, maxDownloads: null }, { requirePassword: true, password: 'pw', limitDownloads: true, maxDownloads: 2 })).toEqual({ password: 'pw', maxDownloads: 2 })
	})
})

describe('shortLink', () => {
	it('keeps the start of the token', () => {
		expect(shortLink('https://example.test/s/G7qZwI6zAbCdEfGhIjKl')).toBe('/s/G7qZwI6z…')
		expect(shortLink('https://example.test/base/s/abc')).toBe('/base/s/abc')
		expect(shortLink('https://example.test/u/abc')).toBe('/u/abc')
	})
})

describe('nameChange', () => {
	it('sends only a changed name, and an empty string to clear it', () => {
		expect(nameChange({ name: 'Discord' }, ' Discord ')).toEqual({})
		expect(nameChange({ name: null }, '  ')).toEqual({})
		expect(nameChange({ name: null }, 'Client review')).toEqual({ name: 'Client review' })
		expect(nameChange({ name: 'Discord' }, '')).toEqual({ name: '' })
	})
})
