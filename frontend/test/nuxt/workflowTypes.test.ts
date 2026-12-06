import { describe, expect, it } from 'vitest'
import { compatible } from '~/utils/workflow'
import { valueFits } from '~/utils/nodePicker'

describe('text settings', () => {
	it('take text, attachments and files, as the server does', () => {
		for (const have of ['string', 'attachment', 'working-attachment', 'file'] as const) {
			expect(compatible('text', have)).toBe(true)
			expect(valueFits('text', have)).toBe(true)
		}
		expect(compatible('text', 'content')).toBe(false)
		expect(valueFits('text', 'number')).toBe(false)
	})
})
