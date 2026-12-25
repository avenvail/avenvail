import type { Definition } from '../../../demo/mock/engine'
import { describe, expect, it } from 'vitest'
import { evaluateRule, mediaEdit, mediaOutputs, ruleResult, render, resolve, seconds, startRunAsync, triggerAccepts } from '../../../demo/mock/engine'
import { stateFromSnapshot, withOrigin } from '../../../demo/mock/store'
import { backfill, parseDefinition, validate } from '../../../demo/mock/workflows'
import { demoStore, fileNamed, snapshot } from './helpers'

const values = { trigger: { file: { name: 'Tea with lemon.jpg', size: 2048, createdAt: '2026-03-04T05:06:07Z', tags: ['food', 'drinks'] } } }

describe('demo templates', () => {
	it('uses the run zone for instants and version 1 local times, leaving calendar dates unchanged', () => {
		expect(render('{{ trigger.file.createdAt | date }}', values, 'America/Chicago')).toBe('2026-03-03')
		expect(render('{{ at | date }}', { at: '2027-01-15T12:00' }, 'Pacific/Kiritimati')).toBe('2027-01-16')
		expect(render('{{ at | date }}', { at: '2027-01-15' }, 'America/Chicago')).toBe('2027-01-15')
	})

	it('renders values and filters like the engine', () => {
		expect(render('{{ trigger.file.name | lower | slug }}', values)).toBe('tea-with-lemon-jpg')
		expect(render('{{ trigger.file.createdAt | date: \'yyyy-MM\' }}', values)).toBe('2026-03')
		expect(render('{{ trigger.file.tags | join: \' + \' }}', values)).toBe('food + drinks')
		expect(render('{{ trigger.file.missing | default: \'none\' }}', values)).toBe('none')
		expect(() => render('{{ trigger.file.missing }}', values)).toThrow(/default/)
		expect(render('{{ trigger.file.missing | optional | date: \'yyyy\' }} receipt', values)).toBe(' receipt')
		expect(render('{{ trigger.file.due | add: -1, \'months\' }}', { trigger: { file: { due: '2027-03-31' } } })).toBe('2027-02-28')
		expect(render('{{ trigger.file.at | add: 1 }}', { trigger: { file: { at: '2027-01-15T23:30:00-06:00' } } })).toBe('2027-01-16T23:30:00-06:00')
		expect(render('{{ trigger.file.at | add: 2, \'weeks\' }}', { trigger: { file: { at: '2027-01-15T09:00' } } })).toBe('2027-01-29T09:00:00')
		expect(() => render('{{ trigger.file.due | add: 1 }}', { trigger: { file: { due: '2027-02-30' } } })).toThrow(/isn't a date/)
		expect(() => render('{{ trigger.file.due | add: \'soon\' }}', { trigger: { file: { due: '2027-02-01' } } })).toThrow(/whole number/)
		expect(() => render('{{ trigger.file.due | add: 1, \'hours\' }}', { trigger: { file: { due: '2027-02-01' } } })).toThrow(/whole number/)
		expect(() => render('{{ trigger.file.due | add }}', { trigger: { file: { due: '2027-02-01' } } })).toThrow(/whole number/)
		expect(() => render('{{ trigger.file.due | add: 1, \'days\', 2 }}', { trigger: { file: { due: '2027-02-01' } } })).toThrow(/whole number/)
		expect(render('{{ trigger.file.due | add: 1 }}', { trigger: { file: { due: ' 2027-02-01 ' } } })).toBe('2027-02-02')
		expect(render('{{ trigger.file.due | add: 1, \'years\' }}', { trigger: { file: { due: '0050-02-01' } } })).toBe('0051-02-01')
		expect(JSON.parse(render('{ "name": {{ trigger.file.name | json }}, "size": {{ trigger.file.size | json }}, "tags": {{ trigger.file.tags | json }}, "quote": {{ trigger.file.quote | json }}, "none": {{ trigger.file.missing | optional | json }} }', { trigger: { file: { ...values.trigger.file, quote: 'Bob\'s "bill"\n' } } })))
			.toEqual({ name: 'Tea with lemon.jpg', size: 2048, tags: ['food', 'drinks'], quote: 'Bob\'s "bill"\n', none: '' })
	})

	it('evaluates condition rules', () => {
		expect(evaluateRule({ value: 'Screenshot 1.png', operator: 'starts-with', operand: 'screenshot' })).toBe(true)
		expect(evaluateRule({ value: 'Screenshot 1.png', operator: 'starts-with', operand: 'screenshot', caseSensitive: true })).toBe(false)
		expect(evaluateRule({ value: ['a', 'b'], operator: 'contains', operand: 'b' })).toBe(true)
		expect(evaluateRule({ value: 12, operator: 'gt', operand: 9 })).toBe(true)
	})
})

describe('demo runs', () => {
	const definition: Definition = {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { mimeTypes: ['image/jpeg'] } },
		steps: [
			{ id: 'describe', type: 'avenvail.ai.describe-image@1', settings: {} },
			{ id: 'tag', type: 'avenvail.core.add-tags@1', settings: { names: ['described'] } },
		],
		edges: [{ from: 'trigger', to: 'describe' }, { from: 'describe', to: 'tag' }],
	}

	it('really runs library steps and simulates AI ones', async () => {
		const store = demoStore()
		const workflow = store.state.workflows[0]!
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const { run, done } = startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(file.detail.tags.map(t => t.name)).toContain('described')
		const describe = run.history.find(h => h.stepId === 'describe')!
		expect(describe.log).toMatch(/Simulated/)
		expect((describe.outputs as { description: string }).description).toMatch(/tea/i)
	})

	it('reports each condition like the backend', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const check: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.file-uploaded@1', settings: {} },
			steps: [{ id: 'check', type: 'avenvail.core.condition@1', settings: { match: 'any', rules: [
				{ value: { ref: 'trigger.file.name' }, operator: 'contains', operand: 'tea' },
				{ value: { ref: 'trigger.file.name' }, operator: 'gt' },
			] } }],
			edges: [{ from: 'trigger', to: 'check' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, check, file, { test: true, delayMs: 0 })
		await done
		const step = run.history.find(h => h.stepId === 'check')!
		expect([step.state, step.errorMessage, step.port]).toEqual(['succeeded', null, 'true'])
		expect((step.outputs as { conditions: unknown[] }).conditions).toEqual([{ met: true }, { met: false, reason: 'no-operand' }])
	})

	it('reports the matched case number like the backend', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const route = (cases: { port: string, value: unknown }[]): Definition => ({
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.file-uploaded@1', settings: {} },
			steps: [{ id: 'route', type: 'avenvail.core.switch@1', settings: { value: { ref: 'trigger.file.name' }, cases } }],
			edges: [{ from: 'trigger', to: 'route' }],
		})
		const matched = startRunAsync(store, store.state.workflows[0]!, route([{ port: 'other', value: 'x' }, { port: 'tea', value: 'TEA WITH LEMON.JPG' }]), file, { test: true, delayMs: 0 })
		await matched.done
		expect(matched.run.history.find(h => h.stepId === 'route')).toMatchObject({ port: 'tea', outputs: { case: 'tea', caseNumber: 2 } })
		const none = startRunAsync(store, store.state.workflows[0]!, route([{ port: 'other', value: 'x' }]), file, { test: true, delayMs: 0 })
		await none.done
		expect(none.run.history.find(h => h.stepId === 'route')).toMatchObject({ port: 'default', outputs: { case: 'default', caseNumber: null } })
	})

	it('compares like the backend: only numbers and dates are ordered, and true never equals text', () => {
		expect(ruleResult({ value: 'a', operator: 'gt', operand: 1 })).toEqual({ met: false, reason: 'incomparable' })
		expect(ruleResult({ value: 'cat', operator: 'gt', operand: 'bat' })).toEqual({ met: false, reason: 'incomparable' })
		expect(ruleResult({ value: '2026-12-11', operator: 'gt', operand: '2026-01-01' })).toEqual({ met: true })
		expect(ruleResult({ value: true, operator: 'equals', operand: 'true' })).toEqual({ met: false })
		expect(ruleResult({ value: 100, operator: 'equals', operand: '100' })).toEqual({ met: true })
		expect(ruleResult({ value: 'PDF', operator: 'equals', operand: 'pdf' })).toEqual({ met: true })
		expect(ruleResult({ operator: 'is-empty' })).toEqual({ met: false })
		expect(ruleResult({ value: null, operator: 'is-null' })).toEqual({ met: true })
		expect(ruleResult({ value: [null], operator: 'contains', operand: '' })).toEqual({ met: false })
	})

	it('leaves the library alone in a test run', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		await startRunAsync(store, store.state.workflows[0]!, definition, file, { test: true, delayMs: 0 }).done
		expect(file.detail.tags.map(t => t.name)).not.toContain('described')
	})

	it('only starts for files the trigger accepts', () => {
		const store = demoStore()
		expect(triggerAccepts(store, definition, fileNamed(store, 'Tea with lemon.jpg'), 'file-uploaded')).toBe(true)
		expect(triggerAccepts(store, definition, fileNamed(store, 'debounce.ts'), 'file-uploaded')).toBe(false)
		expect(triggerAccepts(store, definition, fileNamed(store, 'Tea with lemon.jpg'), 'tag-added')).toBe(false)
		const processed = { ...definition, trigger: { type: 'avenvail.core.file-processed@1', settings: { mimeTypes: ['image'] } } }
		expect(triggerAccepts(store, processed, fileNamed(store, 'Tea with lemon.jpg'), 'file-processed')).toBe(true)
		expect(triggerAccepts(store, processed, fileNamed(store, 'Tea with lemon.jpg'), 'file-uploaded')).toBe(false)
		expect(triggerAccepts(store, processed, fileNamed(store, 'debounce.ts'), 'file-processed')).toBe(false)
		expect(triggerAccepts(store, processed, fileNamed(store, 'Tea with lemon.jpg'), 'file-processed', undefined, { failed: true, waiting: false })).toBe(false)
		const anyOutcome = { ...processed, trigger: { ...processed.trigger, settings: { ...processed.trigger.settings, onlyComplete: false } } }
		expect(triggerAccepts(store, anyOutcome, fileNamed(store, 'Tea with lemon.jpg'), 'file-processed', undefined, { failed: true, waiting: false })).toBe(true)
	})

	it('gives enabled workflows without history a backdated run per file', async () => {
		const store = demoStore()
		await backfill(store)
		const backup = store.state.workflows.find(w => w.workflow.name === 'Back up photos')!
		const runs = store.state.runs.filter(r => r.run.workflowId === backup.workflow.id)
		expect(runs.length).toBeGreaterThan(5)
		expect(runs.every(r => r.run.state === 'succeeded')).toBe(true)
		const file = store.state.files.find(f => f.detail.id === runs[0]!.run.subjectFileId)!
		expect(Date.parse(runs[0]!.run.startedAt!)).toBeGreaterThanOrEqual(Date.parse(file.detail.createdAt))
		expect(Date.parse(runs[0]!.run.startedAt!) - Date.parse(file.detail.createdAt)).toBeLessThan(60_000)
	})

	it('reads media metadata from the file like the server', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		expect(mediaOutputs(file)).toMatchObject({ found: false, seconds: null, hasVideo: false, orientation: null })
		file.detail.width = 1080
		file.detail.height = 1920
		file.detail.media = { durationMs: 92500, format: 'mov', videoCodec: 'h264', audioCodec: 'aac', frameRate: 29.97, bitrate: 8000000, rotation: 90, hasAudio: true, audioChannels: 2, sampleRate: 48000 }
		const read: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.file-processed@1', settings: {} },
			steps: [
				{ id: 'media', type: 'avenvail.media.read-metadata@1', settings: {} },
				{ id: 'values', type: 'avenvail.core.set-values@1', settings: { values: [{ name: 'outcome', value: { template: '{{ trigger.failed }} {{ trigger.waiting }}' } }] } },
			],
			edges: [{ from: 'trigger', to: 'media' }, { from: 'media', to: 'values' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, read, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		const step = run.history.find(h => h.stepId === 'media')!
		expect(step.log ?? '').not.toMatch(/Simulated/)
		expect(step.outputs).toMatchObject({ found: true, duration: 'PT92.5S', seconds: 92.5, orientation: 'portrait', hasVideo: true, videoCodec: 'h264' })
		expect(run.history.find(h => h.stepId === 'values')?.outputs).toMatchObject({ outcome: 'false false' })
	})

	it('fills a Compress video step\'s progress bar before its sample result', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const compress: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [{ id: 'compress', type: 'avenvail.media.compress-video@1', settings: {} }],
			edges: [{ from: 'trigger', to: 'compress' }],
		}
		const seen: (number | null | undefined)[] = []
		const changed = store.changed.bind(store)
		const watched: { run?: ReturnType<typeof startRunAsync>['run'] } = {}
		store.changed = (event, change) => {
			if (event === 'runs.progress') seen.push(watched.run?.steps.find(s => s.stepId === 'compress')?.progress)
			changed(event, change)
		}
		const started = startRunAsync(store, store.state.workflows[0]!, compress, file, { test: false, delayMs: 1 })
		watched.run = started.run
		await started.done
		expect(started.run.run.state).toBe('succeeded')
		expect(seen).toEqual([0, 0.2, 0.4, 0.6, 0.8])
		expect(started.run.steps.find(s => s.stepId === 'compress')).toMatchObject({ state: 'succeeded', progress: null, errorMessage: null })
		expect(started.run.history.find(h => h.stepId === 'compress')?.outputs).toMatchObject({ skipped: false, content: { name: 'Tea with lemon.mp4', mimeType: 'video/mp4' } })
	})

	it('lets edit steps finish at once with their edits waiting on the content', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const edits: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [
				{ id: 'trim', type: 'avenvail.media.trim-video@1', settings: { start: 'PT5S', length: 'PT10S' } },
				{ id: 'resize', type: 'avenvail.media.resize-video@1', settings: { content: { ref: 'steps.trim.content' }, maxHeight: 720 } },
				{ id: 'audio', type: 'avenvail.media.modify-audio@1', settings: { content: { ref: 'steps.resize.content' }, change: 'remove' } },
			],
			edges: [{ from: 'trigger', to: 'trim' }, { from: 'trim', to: 'resize' }, { from: 'resize', to: 'audio' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, edits, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(run.history.find(h => h.stepId === 'trim')?.outputs).toMatchObject({ skipped: false, content: { name: 'Tea with lemon.jpg', pending: 'Trimmed 0:05 to 0:15' } })
		expect(run.history.find(h => h.stepId === 'audio')?.outputs).toMatchObject({ content: { pending: 'Trimmed 0:05 to 0:15, resized to 720 high, audio removed' } })
	})

	it('names the results of Convert video, Extract audio and Extract video frame by the format chosen', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const steps: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [
				{ id: 'trim', type: 'avenvail.media.trim-video@1', settings: { length: 'PT10S' } },
				{ id: 'convert', type: 'avenvail.media.convert-video@1', settings: { content: { ref: 'steps.trim.content' }, format: 'mkv' } },
				{ id: 'audio', type: 'avenvail.media.extract-audio@1', settings: { format: 'opus' } },
				{ id: 'frame', type: 'avenvail.media.extract-video-frame@1', settings: { format: 'webp' } },
			],
			edges: [{ from: 'trigger', to: 'trim' }, { from: 'trim', to: 'convert' }, { from: 'convert', to: 'audio' }, { from: 'audio', to: 'frame' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, steps, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(run.history.find(h => h.stepId === 'convert')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.mkv', mimeType: 'video/x-matroska' } })
		expect(run.history.find(h => h.stepId === 'audio')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.opus', mimeType: 'audio/ogg' } })
		expect(run.history.find(h => h.stepId === 'frame')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.webp', mimeType: 'image/webp' } })
	})

	it('reads trim durations as the editor writes them', () => {
		expect(seconds('PT4M16.2S')).toBeCloseTo(256.2)
		expect(seconds('')).toBeNull()
		expect(seconds('soon')).toBeNull()
		expect(mediaEdit('avenvail.media.trim-video', { start: 'PT5S', end: 'PT1M' })).toBe('trimmed 0:05 to 1:00')
		expect(mediaEdit('avenvail.media.trim-video', { start: 'PT5S', end: '' })).toBe('trimmed from 0:05')
		expect(mediaEdit('avenvail.media.trim-video', { length: 'PT30S' })).toBe('trimmed to the first 0:30')
	})

	it('names Convert video results in WebM and Make GIF results by the format chosen', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const steps: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [
				{ id: 'convert', type: 'avenvail.media.convert-video@1', settings: { format: 'webm', codec: 'vp9' } },
				{ id: 'gif', type: 'avenvail.media.make-gif@1', settings: {} },
				{ id: 'webp', type: 'avenvail.media.make-gif@1', settings: { format: 'animated-webp' } },
			],
			edges: [{ from: 'trigger', to: 'convert' }, { from: 'convert', to: 'gif' }, { from: 'gif', to: 'webp' }],
		}
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, steps, file, { test: false, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(run.history.find(h => h.stepId === 'convert')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.webm', mimeType: 'video/webm' } })
		expect(run.history.find(h => h.stepId === 'gif')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.gif', mimeType: 'image/gif' } })
		expect(run.history.find(h => h.stepId === 'webp')?.outputs).toMatchObject({ content: { name: 'Tea with lemon.webp', mimeType: 'image/webp' } })
	})

	it('settles a step that was starting when the run was canceled', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const compress: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [{ id: 'compress', type: 'avenvail.media.compress-video@1', settings: {} }],
			edges: [{ from: 'trigger', to: 'compress' }],
		}
		const started = startRunAsync(store, store.state.workflows[0]!, compress, file, { test: false, delayMs: 5 })
		started.run.run.cancelRequested = true
		await started.done
		expect(started.run.run.state).toBe('canceled')
		expect(started.run.steps.find(s => s.stepId === 'compress')).toMatchObject({ state: 'canceled', progress: null })
	})

	it('settles a Compress video step that was encoding when the run was canceled', async () => {
		const store = demoStore()
		const file = fileNamed(store, 'Tea with lemon.jpg')
		const compress: Definition = {
			schemaVersion: 1,
			kind: 'library',
			trigger: { type: 'avenvail.core.manual@1', settings: {} },
			steps: [{ id: 'compress', type: 'avenvail.media.compress-video@1', settings: {} }],
			edges: [{ from: 'trigger', to: 'compress' }],
		}
		const changed = store.changed.bind(store)
		const watched: { run?: ReturnType<typeof startRunAsync>['run'] } = {}
		store.changed = (event, change) => {
			if (event === 'runs.progress' && watched.run) watched.run.run.cancelRequested = true
			changed(event, change)
		}
		const started = startRunAsync(store, store.state.workflows[0]!, compress, file, { test: false, delayMs: 1 })
		watched.run = started.run
		await started.done
		expect(started.run.run.state).toBe('canceled')
		expect(started.run.steps.find(s => s.stepId === 'compress')).toMatchObject({ state: 'canceled', progress: null, errorMessage: null })
	})

	it('validates drafts with the catalog', () => {
		const store = demoStore()
		const broken = parseDefinition({ ...definition, steps: [...definition.steps, { id: 'odd', type: 'avenvail.core.nope@1' }] })
		expect(validate(store, broken, 'library').map(i => i.code)).toContain('node_unknown')
		const tagOnly = { ...definition, steps: [definition.steps[1]!], edges: [{ from: 'trigger', to: 'tag' }] }
		expect(validate(store, parseDefinition(tagOnly), 'library').filter(i => i.severity === 'error')).toEqual([])
	})

	it('rejects Switch branch names the step keeps for itself, like the backend', () => {
		const store = demoStore()
		const route = parseDefinition({ ...definition, steps: [{ id: 'route', type: 'avenvail.core.switch@1', settings: { value: 'a', cases: [{ port: 'fine', value: 'a' }, { port: 'error', value: 'b' }] } }], edges: [{ from: 'trigger', to: 'route' }] })
		expect(validate(store, route, 'library').filter(i => i.code === 'switch_branch_reserved').map(i => i.path)).toEqual(['/cases/1/port'])
	})
})

describe('demo files from an email', () => {
	const definition: Definition = {
		schemaVersion: 2,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1' },
		steps: [
			{ id: 'check', type: 'avenvail.core.condition@1', settings: { rules: [{ value: { ref: 'subject.email.from' }, operator: 'exists' }] } },
			{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: { template: '{{ trigger.file.email.subject | default: \'No email\' }}' } } },
		],
		edges: [{ from: 'trigger', to: 'check' }, { from: 'check', port: 'true', to: 'rename' }, { from: 'check', port: 'false', to: 'rename' }],
	}

	it.each([
		['Dishwasher manual.pdf', 'true', 'Your new dishwasher: manual and warranty.pdf'],
		['Tea with lemon.jpg', 'false', 'No email.jpg'],
	])('%s', async (name, port, renamed) => {
		const store = demoStore()
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, definition, fileNamed(store, name), { test: true, delayMs: 0 })
		await done
		expect(run.run.state).toBe('succeeded')
		expect(run.steps.find(s => s.stepId === 'check')!.port).toBe(port)
		expect(run.history.find(h => h.stepId === 'rename')!.outputs).toEqual({ name: renamed })
	})

	it('sets no value from a missing one, so a later step that needs it fails', async () => {
		const store = demoStore()
		const { run, done } = startRunAsync(store, store.state.workflows[0]!, {
			...definition,
			steps: [
				{ id: 'set', type: 'avenvail.core.set-values@1', settings: { values: [{ name: 'sender', value: { ref: 'subject.email.from' } }, { name: 'taken', value: { ref: 'subject.takenAt' } }] } },
				{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: { ref: 'steps.set.sender' } } },
			],
			edges: [{ from: 'trigger', to: 'set' }, { from: 'set', to: 'rename' }],
		}, fileNamed(store, 'debounce.ts'), { test: true, delayMs: 0 })
		await done
		expect(run.history.find(h => h.stepId === 'set')!.outputs).toStrictEqual({ taken: null })
		expect(run.steps.find(s => s.stepId === 'rename')).toMatchObject({ state: 'failed', errorCode: 'input_missing' })
	})

	it('leaves out an optional setting that can\'t be null when its value is', () => {
		const schema = { properties: { size: { 'x-type': 'number' }, label: { 'x-type': 'string', 'x-nullable': true } } } as unknown as ObjectSchema
		expect(resolve({ size: { ref: 'subject.width' }, label: { ref: 'subject.width' } }, { subject: { width: null } }, 'UTC', 2, schema)).toStrictEqual({ label: null })
	})
})

describe('demo dates', () => {
	it('spreads uploads over weeks with the newest a few minutes ago', () => {
		const now = Date.parse('2027-03-10T12:00:00Z')
		const state = stateFromSnapshot(structuredClone(snapshot), now)
		const times = state.files.map(f => Date.parse(f.detail.createdAt)).sort((a, b) => a - b)
		expect(now - times.at(-1)!).toBeLessThan(10 * 60_000)
		expect(now - times[0]!).toBeGreaterThan(7 * 86_400_000)
	})

	it('renames dated screenshots and their folder to match', () => {
		const state = stateFromSnapshot(structuredClone(snapshot), Date.parse('2027-03-10T12:00:00Z'))
		const shots = state.files.filter(f => f.detail.name.startsWith('screenshot '))
		expect(shots.length).toBeGreaterThan(0)
		for (const shot of shots) {
			const d = shot.detail.createdAt
			expect(shot.detail.name.slice(11, 21)).toBe(d.slice(0, 10))
			expect(state.folders.find(f => f.id === shot.detail.folderId)?.name).toMatch(/^\d{4}-\d{2}$/)
		}
	})
})

describe('demo links', () => {
	it('point at the address the demo is served from', () => {
		const moved = withOrigin(structuredClone(snapshot), 'http://127.0.0.1:4180')
		expect(moved.instance.baseUrl).toBe('http://127.0.0.1:4180')
		expect(moved.shares.every(s => s.url.startsWith('http://127.0.0.1:4180/s/'))).toBe(true)
		expect(JSON.stringify(moved)).not.toContain(snapshot.instance.baseUrl)
	})
})
