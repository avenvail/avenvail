import { describe, expect, it } from 'vitest'
import { uploadSessionKey } from '~/composables/useApi'

describe('resumable upload sessions', () => {
	it('keep pastes and ordinary uploads of the same file apart', () => {
		const file = new File(['print(1)'], 'snippet.py', { lastModified: 1_700_000_000_000 })
		const upload = uploadSessionKey(file, 'f1', null)
		expect(uploadSessionKey(file, 'f1', 'paste')).not.toBe(upload)
		expect(uploadSessionKey(file, 'f1', null)).toBe(upload)
		expect(upload).toBe('avenvail.upload:f1:snippet.py:8:1700000000000')
	})
})
