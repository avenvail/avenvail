import { describe, expect, it } from 'vitest'

function definition(steps: Record<string, Record<string, unknown>>, trigger = 'avenvail.core.email-received@1'): WorkflowDefinition {
	return { schemaVersion: 2, kind: 'library', trigger: { type: trigger }, steps: Object.entries(steps).map(([id, settings]) => ({ id, type: 'a.b@1', settings })), edges: [] }
}

describe('readsEmail', () => {
	const steps = {
		'extract': { text: { ref: 'trigger.text' }, fields: [{ key: 'total' }] },
		'values': { values: [{ name: 'total', value: { template: 'Total {{ steps.extract.total | upcase }}' } }] },
		'save-file': { content: { ref: 'trigger.message' } },
		'tag': { target: { ref: 'steps.save-file.file' } },
		'nested': { rules: [{ value: { template: '{{ run.startedAt }} {{trigger.subject}}' } }] },
		'time': { text: { template: 'Got mail at {{ trigger.receivedAt }}, see trigger.text' } },
		'count': { text: { ref: 'trigger.attachmentCount' } },
		'plain': { text: 'trigger.text' },
		'loop': { text: { ref: 'steps.loop.text' } },
	}

	it.each([['extract', true], ['values', true], ['save-file', true], ['tag', true], ['nested', true], ['time', false], ['count', false], ['plain', false], ['loop', false], ['gone', false]])('%s: %s', (id, expected) => {
		expect(readsEmail(definition(steps), id)).toBe(expected)
	})

	it('is about emails only', () => {
		expect(readsEmail(definition(steps, 'avenvail.core.webhook@1'), 'extract')).toBe(false)
	})
})

describe('the email a file came from', () => {
	const graph = new WorkflowGraph({ ...definition({ save: {}, a: {} }, 'avenvail.core.file-uploaded@1'), edges: [{ from: 'trigger', to: 'save' }, { from: 'save', to: 'a' }] })
	const choices = valuesFor(graph, 'a', () => [{ name: 'file', type: 'file', sensitive: false, format: null }])

	it.each(['subject', 'trigger.file', 'steps.save.file'])('is offered on %s with its types, marked as maybe missing', (file) => {
		const email = findChoice(choices, `${file}.email`)!
		expect(email.children!.map(c => [c.path.split('.').at(-1), c.type])).toEqual([['from', 'string'], ['fromName', 'string'], ['subject', 'string'], ['date', 'date-time'], ['messageId', 'string']])
		expect([email, ...email.children!].every(c => c.mayBeMissing)).toBe(true)
		expect(findChoice(choices, `${file}.name`)!.mayBeMissing).toBe(false)
	})

	it.each([
		[{ text: { ref: 'subject.email.from' } }, true],
		[{ text: { template: 'From {{ trigger.file.email.subject | default: \'nobody\' }}' } }, true],
		[{ text: { ref: 'steps.save.file.email.subject' } }, true],
		[{ text: { ref: 'steps.named.sender' } }, true],
		[{ text: { ref: 'steps.extract.email' } }, false],
		[{ text: { ref: 'subject.name' } }, false],
		[{ text: 'subject.email.from' }, false],
	])('is noticed in %j: %s', (settings, expected) => {
		const steps = { step: settings, named: { values: [{ name: 'sender', value: { ref: 'subject.email.from' } }] }, extract: {}, save: {} }
		expect(readsEmail(definition(steps, 'avenvail.core.file-uploaded@1'), 'step')).toBe(expected)
	})
})

describe('values in email workflows', () => {
	it('leaves out the run\'s file, which only other triggers have', () => {
		const sources = (trigger: string) => valuesFor(new WorkflowGraph({ ...definition({ a: {} }, trigger), edges: [{ from: 'trigger', to: 'a' }] }), 'a', () => []).map(c => c.source)
		expect(sources('avenvail.core.email-received@1')).not.toContain('subject')
		expect(sources('avenvail.core.manual@1')).toContain('subject')
	})
})
