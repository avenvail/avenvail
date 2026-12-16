import { describe, expect, it } from 'vitest'
import { choiceFits, compatible, filterChoices, suggestValue } from '~/utils/workflow'
import type { ValueChoice } from '~/utils/workflow'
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

describe('formats', () => {
	const choice = (path: string, type: ValueChoice['type'], format: string | null): ValueChoice => ({ path, type, format, source: 'transcribe', label: path, mayBeMissing: false })
	const text = choice('steps.transcribe.text', 'working-attachment', 'text')
	const segments = choice('steps.transcribe.segments', 'working-attachment', 'transcript-segments')
	const unknown = choice('steps.other.out', 'working-attachment', null)

	it('offer only outputs of a format the setting reads, and outputs with no format', () => {
		expect(filterChoices([text, segments, unknown], 'working-attachment', ['transcript-segments']).map(c => c.path))
			.toEqual(['steps.transcribe.segments', 'steps.other.out'])
		expect(filterChoices([text, segments], 'working-attachment').length).toBe(2)
		expect(choiceFits('working-attachment', ['transcript-segments'], text)).toBe(false)
	})

	it('suggest readable text for text settings, not structured data', () => {
		expect(suggestValue([segments, text], 'text')).toBe('steps.transcribe.text')
		expect(suggestValue([text, segments], 'working-attachment', ['transcript-segments'])).toBe('steps.transcribe.segments')
	})
})
