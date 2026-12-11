import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, ref } from 'vue'
import { AutomationsControlSwitchBuilder } from '#components'
import type { SwitchCase } from '~/utils/switchCases'
import type { SettingSchema, ValueChoice } from '~/utils/workflow'

const schema: SettingSchema = {
	'x-type': 'list',
	'maxItems': 20,
	'items': {
		type: 'object',
		properties: {
			port: { 'x-type': 'string', 'pattern': '^[a-z0-9][a-z0-9-]{0,39}$' },
			value: { 'x-type': 'any' },
		},
		required: ['port'],
	},
}
const valueSchema: SettingSchema = { 'x-type': 'any', 'x-bindable': true }

const choices: ValueChoice[] = [
	{ path: 'steps.ai.category', type: 'string', source: 'ai', label: 'category', title: 'Category', mayBeMissing: false },
	{ path: 'steps.ocr.hasText', type: 'boolean', source: 'ocr', label: 'hasText', title: 'Has text', mayBeMissing: false },
	{ path: 'trigger.file', type: 'file', source: 'trigger', label: 'file', mayBeMissing: false, children: [
		{ path: 'trigger.file.width', type: 'number', source: 'trigger', label: 'width', mayBeMissing: false },
		{ path: 'trigger.file.takenAt', type: 'date-time', source: 'trigger', label: 'takenAt', mayBeMissing: true },
	] },
]

async function mountBuilder(initial: SwitchCase[] | undefined, value?: unknown, options: { strict?: boolean, caseSensitive?: boolean } = {}) {
	const cases = ref<SwitchCase[] | undefined>(initial)
	const on = ref<unknown>(value)
	const renames: [string, string, boolean][] = []
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({
				node: undefined,
				stepId: 'route',
				choices,
				issues: [],
				suggested: new Set<string>(),
				readonly: false,
				bindable: true,
				settings: { cases: cases.value, value: on.value, caseSensitive: options.caseSensitive },
				workflowKind: 'library',
				strict: options.strict ?? false,
				sourceLabel: (s: string) => s === 'ai' ? 'Classify' : s === 'ocr' ? 'Extract text' : s === 'trigger' ? 'Trigger' : s,
				sourceIcon: () => undefined,
				renameBranch: (from: string, to: string, stillUsed: boolean) => { renames.push([from, to, stillUsed]) },
				unsuggest: () => {},
				touch: () => {},
				update: () => {},
			})))
			return () => h(AutomationsControlSwitchBuilder, {
				'schema': schema,
				'valueSchema': valueSchema,
				'path': '/cases',
				'names': ['cases'],
				'cases': cases.value,
				'value': on.value,
				'onUpdate:cases': (v: SwitchCase[] | undefined) => { cases.value = v },
				'onUpdate:value': (v: unknown) => { on.value = v },
			})
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, cases, value: on, renames }
}

type Wrapper = Awaited<ReturnType<typeof mountBuilder>>['wrapper']
const text = (wrapper: Wrapper, id: string) => wrapper.findAll(`[data-testid="${id}"]`).map(e => e.text())
const category = { ref: 'steps.ai.category' }

describe('SwitchBuilder', () => {
	it('loads saved cases with an explanation for each and a branch preview', async () => {
		const { wrapper } = await mountBuilder([{ port: 'receipts', value: 'receipt' }, { port: 'other', value: 'invoice' }, { port: 'receipts', value: 'bill' }], category)
		expect(text(wrapper, 'case-label')).toEqual(['Case 1', 'Case 2', 'Case 3'])
		expect(text(wrapper, 'case-explanation')[0]).toBe('Routes to receipts when Classify › Category equals “receipt”.')
		expect(text(wrapper, 'case-shared')).toEqual(['Shares the receipts branch with case 1.'])
		expect(wrapper.get('[data-testid="branch-text-receipts"]').text()).toBe('When the value equals “receipt” or “bill”.')
		expect(wrapper.get('[data-testid="branch-default"]').text()).toBe('Otherwise')
		expect(wrapper.get('[data-testid="branch-text-default"]').text()).toBe('Runs when none of the cases match.')
		expect(wrapper.get('[data-testid="switch-fallback"]').text()).toContain('Only the first case that matches runs.')
	})

	it('shows the empty state and adds, edits and removes cases', async () => {
		const { wrapper, cases } = await mountBuilder(undefined, category)
		expect(wrapper.get('[data-testid="cases-empty"]').text()).toContain('No cases configured. Add a case to route matching values to a workflow branch.')
		await wrapper.get('[data-testid="add-case"]').trigger('click')
		expect(cases.value).toEqual([{}])
		const branch = wrapper.get('input[data-testid="case-branch"]')
		await branch.setValue('Big Receipts')
		expect(cases.value).toEqual([{}])
		await branch.trigger('blur')
		expect(cases.value).toEqual([{ port: 'big-receipts' }])
		await wrapper.get('[data-testid="case-remove"]').trigger('click')
		expect(cases.value).toEqual([])
	})

	it('moves connections when a branch is renamed, but not while another case still uses the old name', async () => {
		const { wrapper, cases, renames } = await mountBuilder([{ port: 'receipt', value: 'a' }, { port: 'docs', value: 'b' }, { port: 'docs', value: 'c' }], category)
		const inputs = wrapper.findAll('input[data-testid="case-branch"]')
		await inputs[0]!.setValue('receipts')
		await inputs[0]!.trigger('blur')
		await inputs[1]!.setValue('papers')
		await inputs[1]!.trigger('keydown', { key: 'Enter' })
		expect(renames).toEqual([['receipt', 'receipts', false], ['docs', 'papers', true]])
		expect(cases.value!.map(c => c.port)).toEqual(['receipts', 'papers', 'docs'])
	})

	it('offers True and False for a yes-or-no value', async () => {
		const { wrapper, cases } = await mountBuilder([{ port: 'yes' }], { ref: 'steps.ocr.hasText' })
		await wrapper.get('[data-testid="boolean-false"]').trigger('click')
		expect(cases.value).toEqual([{ port: 'yes', value: false }])
		expect(text(wrapper, 'case-explanation')[0]).toBe('Routes to yes when Extract text › Has text equals false.')
	})

	it('flags reserved names, mistyped numbers and values an earlier case already matches', async () => {
		const { wrapper } = await mountBuilder([{ port: 'default', value: 1 }, { port: 'small', value: '100' }, { port: 'same', value: 1 }], { ref: 'trigger.file.width' })
		const problems = text(wrapper, 'control-problem')
		expect(problems).toContain('“default” is used by the step itself. Choose another name.')
		expect(problems).toContain('Enter a number. Text is compared as text, not as a number.')
		expect(problems).toContain('Case 1 already matches this value, so this case never runs.')
		expect(wrapper.get('[data-testid="branches-notice"]').text()).toBe('Finish the cases above to see each branch.')
	})

	it('shows missing settings only after a publish or test attempt', async () => {
		const quiet = await mountBuilder([{}])
		expect(text(quiet.wrapper, 'control-problem')).toEqual([])
		const strict = await mountBuilder([{}], undefined, { strict: true })
		expect(text(strict.wrapper, 'control-problem')).toEqual(['Choose a value to evaluate.', 'Enter the value to match.', 'Enter a branch name.'])
	})

	it('marks a branch that never runs because an earlier case matches its values first', async () => {
		const { wrapper } = await mountBuilder([{ port: 'images', value: 'png' }, { port: 'photos', value: 'PNG' }], category)
		expect(wrapper.get('[data-testid="branch-photos"]').attributes('data-invalid')).toBe('true')
		expect(wrapper.get('[data-testid="branch-text-photos"]').text()).toBe('Never runs: an earlier case matches its values first.')
	})

	it('warns about a reserved name while it is typed and does not call it shared', async () => {
		const { wrapper } = await mountBuilder([{ port: 'default', value: 'a' }, {}], category)
		const input = wrapper.findAll('input[data-testid="case-branch"]')[1]!
		await input.setValue('default')
		expect(text(wrapper, 'control-problem')).toContain('“default” is used by the step itself. Choose another name.')
		expect(text(wrapper, 'case-shared')).toEqual([])
	})

	it('keeps a branch name typed but not yet confirmed when the editor closes', async () => {
		const { wrapper, cases, renames } = await mountBuilder([{ port: 'receipt', value: 'a' }], category)
		await wrapper.get('input[data-testid="case-branch"]').setValue('receipts')
		wrapper.unmount()
		expect(cases.value).toEqual([{ port: 'receipts', value: 'a' }])
		expect(renames).toEqual([['receipt', 'receipts', false]])
	})

	it('asks for a date when the value to evaluate is a date', async () => {
		const { wrapper } = await mountBuilder([{ port: 'old', value: 'png' }], { ref: 'trigger.file.takenAt' })
		expect(text(wrapper, 'control-problem')).toContain('Enter a date.')
	})
})
