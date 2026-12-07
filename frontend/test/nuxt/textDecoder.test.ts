import { describe, expect, it } from 'vitest'
import { textDecoder } from '~/utils/fileIcon'

describe('textDecoder', () => {
	it('decodes text in the charset of its detected type', () => {
		const utf16 = new Uint8Array([0xFF, 0xFE, 0x47, 0, 0x72, 0, 0xFC, 0])
		expect(textDecoder('text/plain; charset=utf-16le').decode(utf16)).toBe('Grü')
		expect(textDecoder('text/plain; charset=iso-8859-1').decode(new Uint8Array([0x43, 0x61, 0x66, 0xE9]))).toBe('Café')
		expect(textDecoder('text/plain; charset=utf-8').decode(new TextEncoder().encode('Grüße'))).toBe('Grüße')
	})

	it('falls back to UTF-8 without a charset or for one it does not know', () => {
		expect(textDecoder('text/html').encoding).toBe('utf-8')
		expect(textDecoder('text/plain; charset=made-up').encoding).toBe('utf-8')
		expect(textDecoder().encoding).toBe('utf-8')
	})
})
