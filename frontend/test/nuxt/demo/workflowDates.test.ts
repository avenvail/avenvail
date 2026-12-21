import { describe, expect, it } from 'vitest'
import type { Definition } from '../../../demo/mock/engine'
import { definitionZones, evaluateRule, render, startRunAsync } from '../../../demo/mock/engine'
import { simulatedWait } from '../../../demo/mock/workflowDates'
import { validate } from '../../../demo/mock/workflows'
import { demoApi, demoStore, fileNamed } from './helpers'

const schedule: Definition = { schemaVersion: 2, kind: 'library', trigger: { type: 'avenvail.core.schedule@1' }, steps: [], edges: [] }
const chicago = 'America/Chicago'
const kiritimati = 'Pacific/Kiritimati'

describe('demo workflow versions', () => {
	it('saves the account zone and rejects a fixed wait in a gap in that zone', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const path = '/api/v1/account/time-zone'
		expect((await api('PUT', path, { timeZone: chicago })).status).toBe(204)
		expect((await api('GET', '/api/v1/auth/me')).body).toMatchObject({ timeZone: chicago, timeZoneNoticePending: false })
		const wait: Definition = {
			...schedule,
			steps: [{ id: 'wait', type: 'avenvail.core.wait@1', settings: { until: '2026-03-08T02:30' } }],
			edges: [{ from: 'trigger', to: 'wait' }],
		}
		expect(validate(store, wait, 'library')).toMatchObject([{ code: 'wait_time_invalid', stepId: 'wait', path: '/until' }])
		expect((await api('PUT', path, { timeZone: null })).status).toBe(204)
		expect(validate(store, wait, 'library')).toEqual([])
	})

	it('allows installed aliases but rejects unknown zones and fixed offsets', () => {
		const store = demoStore()
		const check = (timeZone: string) => validate(store, {
			...schedule, options: { timeZone }, trigger: { ...schedule.trigger, settings: { timeZone } },
		}, 'library').map(i => i.code)
		expect(check('Etc/UTC')).toEqual([])
		for (const zone of ['+06:00', 'Nowhere/Unknown']) expect(check(zone)).toEqual(['option_invalid', 'schedule_time_zone_invalid'])
	})

	it('inherits the account or server zone unless the workflow or schedule overrides it', () => {
		const me = { ...demoStore().state.me, timeZone: chicago, defaultTimeZone: 'Asia/Kathmandu' }
		const account = { id: chicago, source: 'account' }
		expect(definitionZones(schedule, me)).toEqual({ timeZone: account, scheduleTimeZone: account })
		expect(definitionZones(schedule, { ...me, timeZone: null }).scheduleTimeZone).toEqual({ id: 'Asia/Kathmandu', source: 'server' })
		const workflow = { ...schedule, options: { timeZone: kiritimati } }
		expect(definitionZones(workflow, me).scheduleTimeZone).toEqual({ id: kiritimati, source: 'workflow' })
		const trigger = { ...schedule.trigger, settings: { timeZone: 'Europe/London' } }
		expect(definitionZones({ ...workflow, trigger }, me).scheduleTimeZone).toEqual({ id: 'Europe/London', source: 'schedule' })
		expect(definitionZones({ ...workflow, schemaVersion: 1 }, me).scheduleTimeZone).toEqual({ id: 'UTC', source: 'fallback' })
	})

	it('creates inheriting workflows and templates but pins the old UTC default for a version 1 import', async () => {
		const store = demoStore()
		store.state.me.timeZone = chicago
		const api = demoApi(store)
		const fresh = await api('POST', '/api/v1/workflows', { name: 'Fresh' })
		const added = await api('POST', '/api/v1/workflows/import', { templateId: 'avenvail.ocr.searchable-images' })
		for (const { body } of [fresh, added]) {
			const detail = await api('GET', `/api/v1/workflows/${body.id}`)
			expect(detail.body).toMatchObject({ draft: { schemaVersion: 2 }, timeZone: { id: chicago, source: 'account' } })
		}
		const legacy = await api('POST', '/api/v1/workflows/import', { template: { definition: { ...schedule, schemaVersion: 1 } } })
		const detail = await api('GET', `/api/v1/workflows/${legacy.body.id}`)
		expect(detail.body.draft).toMatchObject({ schemaVersion: 2, options: { timeZone: 'UTC' } })
		expect(detail.body.draft.trigger.settings.timeZone).toBeUndefined()
	})

	it('only upgrades on definition edits and restores version 1 on discard', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const workflow = store.state.workflows[0]!
		const path = `/api/v1/workflows/${workflow.workflow.id}`
		const legacy = { ...schedule, schemaVersion: 1, options: { timeZone: chicago } }
		workflow.draft = structuredClone(legacy)
		workflow.published = structuredClone(legacy)
		const layout = await api('PUT', path + '/draft', { definition: { options: legacy.options, ...schedule, schemaVersion: 1 }, layout: { positions: {} } })
		expect(layout.body.upgradedDefinition).toBeUndefined()
		expect(workflow.workflow.draftChanged).toBe(false)
		const trigger = { ...schedule.trigger, settings: { at: '10:00' } }
		const edit = await api('PUT', path + '/draft', { definition: { ...legacy, trigger } })
		expect(edit.body.upgradedDefinition).toMatchObject({ schemaVersion: 2, options: { timeZone: chicago }, trigger: { settings: { at: '10:00', timeZone: 'UTC' } } })
		expect(workflow.draft).toEqual(edit.body.upgradedDefinition)
		expect(workflow.published).toEqual(legacy)
		await api('POST', path + '/discard')
		expect(workflow.draft).toEqual(legacy)
		expect(workflow.workflow.draftChanged).toBe(false)
	})
})

describe('demo workflow calendar', () => {
	it('keeps wall times as written and compares days when either value is a date', () => {
		expect(render('{{ at | date }}', { at: '2027-01-15T12:00' }, kiritimati, 2)).toBe('2027-01-15')
		expect(render('{{ at | date }}', { at: '2027-01-15T12:00Z' }, kiritimati, 2)).toBe('2027-01-16')
		const after = { value: '2027-01-16T05:59Z', operator: 'gt', operand: '2027-01-15' }
		expect(evaluateRule(after)).toBe(true)
		expect(evaluateRule(after, chicago)).toBe(false)
		expect(evaluateRule({ ...after, value: '2027-01-16T06:00Z' }, chicago)).toBe(true)
		expect(evaluateRule({ value: '2027-01-15T09:00', operator: 'equals', operand: '2027-01-15T15:00Z' }, chicago)).toBe(true)
	})

	it('resolves local midnight, ambiguous times, half-hour gaps, fractional offsets and instants', () => {
		expect(simulatedWait('2027-01-15', 'Asia/Kathmandu')?.resumeAt).toBe('2027-01-14T18:15:00.000Z')
		expect(simulatedWait('2027-11-07T01:30', chicago)?.resumeAt).toBe('2027-11-07T06:30:00.000Z')
		expect(simulatedWait('2027-10-03T02:18:55', 'Australia/Lord_Howe')?.resumeAt).toBe('2027-10-02T15:30:00.000Z')
		expect(simulatedWait('2027-01-15T09:00-03:30', kiritimati)?.resumeAt).toBe('2027-01-15T12:30:00.000Z')
	})

	it('uses a single run snapshot for Wait history, Switch and Set field', async () => {
		const store = demoStore()
		store.state.me.timeZone = chicago
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const field = store.state.fields.find(f => f.type === 'date')!
		const value = '2027-01-16T04:00Z'
		const definition: Definition = {
			...schedule,
			steps: [
				{ id: 'wait', type: 'avenvail.core.wait@1', settings: { until: '2027-03-14T02:30' } },
				{ id: 'switch', type: 'avenvail.core.switch@1', settings: { value, cases: [{ port: 'match', value: '2027-01-15' }] } },
				{ id: 'set', type: 'avenvail.core.set-field@1', settings: { field: { id: field.id }, value } },
			],
			edges: [{ from: 'trigger', to: 'wait' }, { from: 'wait', to: 'switch' }, { from: 'switch', port: 'match', to: 'set' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, definition, file, { test: false, delayMs: 0 })
		store.state.me.timeZone = kiritimati
		await done
		expect(run.run.timeZone).toBe(chicago)
		expect(run.history.find(h => h.stepId === 'wait')?.log).toContain('Adjusted to 3:00 AM (UTC-05:00)')
		expect(run.history.find(h => h.stepId === 'switch')?.port).toBe('match')
		expect(file.detail.fields.find(f => f.fieldId === field.id)?.value).toBe('2027-01-15')
	})
})
