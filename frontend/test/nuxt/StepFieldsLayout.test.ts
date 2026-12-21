import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, reactive, ref } from 'vue'
import { AutomationsStepFields } from '#components'
import type { InspectorSection, SettingEntry, SettingSchema } from '~/utils/workflow'

const half = (title: string, extra: Partial<SettingSchema> = {}): SettingSchema => ({ 'x-type': 'string', title, 'x-span': 'half', ...extra })
const full = (title: string, extra: Partial<SettingSchema> = {}): SettingSchema => ({ 'x-type': 'string', title, ...extra })

async function mountFields(fields: SettingEntry[], initial: Record<string, unknown> = {}) {
	const settings = reactive<Record<string, unknown>>({ ...initial })
	const issues = ref<{ path: string, code: string, message: string, severity: string }[]>([])
	const ctx = computed(() => ({ node: undefined, stepId: 'step', choices: [], issues: issues.value, suggested: new Set<string>(), readonly: false, bindable: false, settings, workflowKind: 'library', sourceLabel: (s: string) => s, sourceIcon: () => undefined, unsuggest: () => {}, touch: () => {}, update: () => {} }))
	const properties = Object.fromEntries(fields)
	const form = {
		ctx,
		required: computed(() => new Set<string>()),
		visible: (entries: SettingEntry[]) => entries.filter(([, schema]) => isVisible(schema, settings, properties)),
		hideLabel: () => false,
		update: (key: string, value: unknown) => { settings[key] = value },
	}
	const section: InspectorSection = { id: 'main', kind: 'main', fields }
	const Host = defineComponent({
		setup() {
			provide('workflow-step-form', form)
			provide('workflow-field', ctx)
			return () => h(AutomationsStepFields, { section })
		},
	})
	const wrapper = await mountSuspended(Host)
	const rows = () => wrapper.get('[data-testid="setting-rows"]').element.children
	const layout = () => [...rows()].map(row => ({
		paired: (row as HTMLElement).dataset.paired === 'true',
		keys: [...row.querySelectorAll('[data-testid^="setting-/"]')].map(el => el.getAttribute('data-testid')!.slice('setting-/'.length)),
	}))
	return { wrapper, settings, issues, layout }
}

describe('StepFields layout', () => {
	it('pairs half-width settings and keeps the rest on their own rows', async () => {
		const { layout } = await mountFields([['calendar', half('Calendar')], ['title', half('Title')], ['starts', half('Starts')], ['ends', half('Ends')], ['description', full('Description', { 'x-multiline': true })]])
		expect(layout()).toEqual([
			{ paired: true, keys: ['calendar', 'title'] },
			{ paired: true, keys: ['starts', 'ends'] },
			{ paired: false, keys: ['description'] },
		])
	})

	it('gives a half-width setting the row when its partner is hidden, and never pairs across a hidden setting', async () => {
		const { layout, settings, wrapper } = await mountFields([
			['kind', full('Kind')],
			['min', half('Minimum', { 'x-visible-when': { setting: 'kind', equals: 'number' } })],
			['max', half('Maximum', { 'x-visible-when': { setting: 'kind', equals: 'range' } })],
			['note', full('Note', { 'x-visible-when': { setting: 'kind', equals: 'range' } })],
			['other', half('Other')],
		], { kind: 'number' })
		expect(layout()).toEqual([
			{ paired: false, keys: ['kind'] },
			{ paired: false, keys: ['min'] },
			{ paired: false, keys: ['other'] },
		])
		settings.kind = 'range'
		await wrapper.vm.$nextTick()
		expect(layout()).toEqual([
			{ paired: false, keys: ['kind'] },
			{ paired: false, keys: ['max'] },
			{ paired: false, keys: ['note'] },
			{ paired: false, keys: ['other'] },
		])
	})

	it('lines paired settings up on a shared subgrid and keeps their errors', async () => {
		const { wrapper, issues } = await mountFields([['host', half('Host')], ['port', half('Port')]])
		issues.value = [{ path: '/port', code: 'required', message: 'Port is required.', severity: 'error' }]
		await wrapper.vm.$nextTick()
		const fields = wrapper.findAll('[data-testid^="setting-/"]')
		for (const field of fields) expect(field.classes()).toContain('@paired/settings:grid-rows-subgrid')
		expect(wrapper.get('[data-testid="setting-/port"]').text()).toContain('Port is required.')
	})
})
