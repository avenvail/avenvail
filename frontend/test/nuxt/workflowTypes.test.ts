import { describe, expect, it } from 'vitest'
import { choiceFits, compatible, filterChoices, suggestValue } from '~/utils/workflow'
import { connectionStatus, consumes } from '~/utils/nodePicker'
import type { NodeItem, NodeOutput, ValueChoice } from '~/utils/workflow'

describe('text settings', () => {
	it('take text, attachments and files, as the server does', () => {
		for (const have of ['string', 'attachment', 'working-attachment', 'file'] as const) {
			expect(compatible('text', have)).toBe(true)
		}
		expect(compatible('text', 'content')).toBe(false)
		expect(compatible('text', 'number')).toBe(false)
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
		expect(suggestValue([segments], 'text', ['transcript-segments'])).toBe('steps.transcribe.segments')
	})

	it('rank steps that read a source output only when its format fits', () => {
		const step = (accepts?: string[]) => ({ settings: { type: 'object', properties: { segments: { 'x-type': 'working-attachment', 'x-bindable': true, 'x-accepts': accepts } } } }) as unknown as NodeItem
		const output = (format: string | null) => [{ name: 'out', type: 'working-attachment', sensitive: false, format }] as NodeOutput[]
		expect(consumes(step(['transcript-segments']), output('text'))).toBe(false)
		expect(consumes(step(['transcript-segments']), output('transcript-segments'))).toBe(true)
		expect(consumes(step(['transcript-segments']), output(null))).toBe(true)
		expect(consumes(step(), output('text'))).toBe(true)
	})
})

describe('connection status', () => {
	it('is ready when one option fits an instance connection, even if another option is unlisted', () => {
		const need = { optional: true, options: [{ capability: 'media', version: 1, features: ['encode'] }, { capability: 'other', version: 1, features: [] }] }
		const instance = [{ key: 'media@1', offers: [['probe', 'encode']] }]
		expect(connectionStatus(need as never, () => false, instance)).toBe('ready')
		expect(connectionStatus(need as never, () => false, [{ key: 'media@1', offers: [['probe']] }])).toBe('unknown')
		expect(connectionStatus({ ...need, options: [need.options[0]!] } as never, () => false, [{ key: 'media@1', offers: [['probe']] }])).toBe('missing')
	})
})
