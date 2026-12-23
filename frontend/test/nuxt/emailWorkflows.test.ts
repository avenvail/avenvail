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

describe('values in email workflows', () => {
	it('leaves out the run\'s file, which only other triggers have', () => {
		const sources = (trigger: string) => valuesFor(new WorkflowGraph({ ...definition({ a: {} }, trigger), edges: [{ from: 'trigger', to: 'a' }] }), 'a', () => []).map(c => c.source)
		expect(sources('avenvail.core.email-received@1')).not.toContain('subject')
		expect(sources('avenvail.core.manual@1')).toContain('subject')
	})
})
