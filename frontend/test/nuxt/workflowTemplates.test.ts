import { describe, expect, it } from 'vitest'
import catalog from '~~/../workflow-library/catalog.json'
import en from '~~/i18n/locales/en.json'

function resource(extra: Partial<TemplateResource> = {}): TemplateResource {
	return { key: 'ai', type: 'connection', name: 'AI connection', description: null, required: true, fieldKey: null, fieldType: null, fieldOptions: null, capability: 'ai.chat', capabilityVersion: 1, features: [], limitsTrigger: false, ...extra }
}

function template(name: string, extra: Partial<TemplateItem> = {}): TemplateItem {
	return {
		id: `avenvail.test.${name}`, slug: name, pluginId: 'avenvail.test', name, description: `${name} description`, icon: null, category: 'file-organization',
		keywords: [], capabilities: [], overview: [], kind: 'library', triggerType: null, stepTypes: [], available: true, unavailable: null, missing: [],
		resources: [], inputs: [], definition: null, layout: null, ...extra,
	}
}

function input(extra: Partial<TemplateInput> = {}): TemplateInput {
	return { key: 'x', type: 'text', name: 'X', description: null, required: true, default: null, options: null, min: null, max: null, integer: false, maxLength: null, suggestions: null, ...extra }
}

const receipts = template('Extract receipt details', { category: 'document-processing', keywords: ['invoices', 'expenses'], capabilities: ['ai'], resources: [resource()] })
const screenshots = template('Sort screenshots', { capabilities: ['ai'], resources: [resource()] })
const ocr = template('Make images searchable', { category: 'search', capabilities: ['ocr'], available: false, unavailable: 'plugin-off' })
const archive = template('Archive old files', { category: 'maintenance' })
const all = [receipts, screenshots, ocr, archive]

describe('template status', () => {
	it('is unavailable when the plugin is off, needs setup when a required connection has nothing that fits, and is ready otherwise', () => {
		expect(templateStatus(ocr, () => true)).toBe('unavailable')
		expect(templateStatus(receipts, () => false)).toBe('setup')
		expect(templateStatus(receipts, () => true)).toBe('ready')
		expect(templateStatus(template('Optional', { resources: [resource({ required: false })] }), () => false)).toBe('ready')
		expect(templateStatus(archive, () => false)).toBe('ready')
	})
})

describe('template filters', () => {
	const statusOf = (item: TemplateItem) => templateStatus(item, () => false)
	const none = { query: '', category: null, capabilities: [], status: null }
	const names = (items: TemplateItem[]) => items.map(i => i.name)

	it('matches every typed word against the name, description and keywords', () => {
		expect(names(filterTemplates(all, { ...none, query: 'expenses' }, statusOf))).toEqual(['Extract receipt details'])
		expect(names(filterTemplates(all, { ...none, query: 'RECEIPT inv' }, statusOf))).toEqual(['Extract receipt details'])
		expect(names(filterTemplates(all, { ...none, query: 'receipt cats' }, statusOf))).toEqual([])
	})

	it('filters by category, every chosen capability and availability', () => {
		expect(names(filterTemplates(all, { ...none, category: 'maintenance' }, statusOf))).toEqual(['Archive old files'])
		expect(names(filterTemplates(all, { ...none, capabilities: ['ai'] }, statusOf))).toEqual(['Extract receipt details', 'Sort screenshots'])
		expect(names(filterTemplates(all, { ...none, capabilities: ['ai', 'ocr'] }, statusOf))).toEqual([])
		expect(names(filterTemplates(all, { ...none, status: 'unavailable' }, statusOf))).toEqual(['Make images searchable'])
		expect(names(filterTemplates(all, { ...none, status: 'setup' }, statusOf))).toEqual(['Extract receipt details', 'Sort screenshots'])
		expect(names(filterTemplates(all, { ...none, status: 'ready' }, statusOf))).toEqual(['Archive old files'])
	})

	it('counts templates by category', () => {
		expect(Object.fromEntries(categoryCounts(all))).toEqual({ 'document-processing': 1, 'file-organization': 1, 'search': 1, 'maintenance': 1 })
	})
})

describe('template inputs', () => {
	it('starts from the defaults', () => {
		expect(inputDefaults([input({ key: 'n', type: 'number', default: 3 }), input({ key: 'b', type: 'boolean' }), input({ key: 't' })])).toEqual({ n: 3, b: false, t: null })
	})

	it('checks values like the server', () => {
		expect(inputProblem(input(), '  ')).toEqual({ code: 'required' })
		expect(inputProblem(input({ required: false }), null)).toBeNull()
		expect(inputProblem(input({ maxLength: 3 }), 'abcd')).toEqual({ code: 'tooLong', max: 3 })
		const number = input({ type: 'number', min: 1, max: 10, integer: true })
		expect(inputProblem(number, 0)).toEqual({ code: 'tooSmall', min: 1 })
		expect(inputProblem(number, 11)).toEqual({ code: 'tooLarge', max: 10 })
		expect(inputProblem(number, 2.5)).toEqual({ code: 'notWhole' })
		expect(inputProblem(number, 5)).toBeNull()
		const choice = input({ type: 'choice', options: [{ value: 'short', label: 'Short' }] })
		expect(inputProblem(choice, 'long')).toEqual({ code: 'notOption' })
		expect(inputProblem(choice, 'short')).toBeNull()
	})

	it('sends trimmed text and nothing for empty optional inputs', () => {
		const inputs = [input({ key: 'a' }), input({ key: 'b', required: false }), input({ key: 'c', type: 'number' })]
		expect(inputValues(inputs, { a: ' German ', b: '', c: 4 })).toEqual({ a: 'German', b: null, c: 4 })
	})

	it('sends null for a cleared optional input that has a default, so the default is not restored', () => {
		const inputs = [input({ key: 'language', required: false, default: 'English' }), input({ key: 'tags', type: 'number', required: false, default: 5 })]
		expect(inputValues(inputs, { language: '  ', tags: null })).toEqual({ language: null, tags: null })
	})

	it('sends choice values exactly as the template defines them', () => {
		const choice = input({ key: 'mode', type: 'choice', options: [{ value: ' padded ', label: 'Padded' }] })
		expect(inputValues([choice], { mode: ' padded ' })).toEqual({ mode: ' padded ' })
	})
})

describe('template fields', () => {
	const fields = [
		{ id: '1', key: 'total', label: 'Amount', type: 'text' },
		{ id: '2', key: 'merchant-name', label: 'Merchant', type: 'long-text' },
		{ id: '3', key: 'when', label: 'Receipt date', type: 'text' },
	]

	it('maps a template field to an existing one with the same key or name when the type fits', () => {
		expect(matchingField(resource({ type: 'field', name: 'Merchant', fieldKey: 'merchant', fieldType: 'text' }), fields)?.id).toBe('2')
		expect(matchingField(resource({ type: 'field', name: 'Total', fieldKey: 'total', fieldType: 'number' }), fields)).toBeUndefined()
		expect(matchingField(resource({ type: 'field', name: 'Receipt date', fieldKey: 'receipt-date', fieldType: 'date' }), fields)).toBeUndefined()
	})

	it('reuses a choice field only when it has every template option', () => {
		const priority = resource({ type: 'field', name: 'Priority', fieldKey: 'priority', fieldType: 'choice', fieldOptions: ['Low', 'High'] })
		expect(fieldFits(priority, { type: 'choice', options: ['Low', 'High', 'Urgent'] })).toBe(true)
		expect(fieldFits(priority, { type: 'choice', options: ['Low'] })).toBe(false)
		expect(fieldFits(priority, { type: 'text' })).toBe(false)
	})

	it('puts text in a long-text field but never long text in a text field', () => {
		expect(fieldFits({ fieldType: 'text', fieldOptions: null }, { type: 'long-text' })).toBe(true)
		expect(fieldFits({ fieldType: 'long-text', fieldOptions: null }, { type: 'text' })).toBe(false)
		expect(fieldFits({ fieldType: 'long-text', fieldOptions: null }, { type: 'long-text' })).toBe(true)
	})

	it('reports an existing field that holds the key but cannot take the values', () => {
		const total = resource({ type: 'field', name: 'Total', fieldKey: 'total', fieldType: 'number' })
		expect(fieldCollision(total, fields)?.id).toBe('1')
		expect(fieldCollision(resource({ type: 'field', name: 'Total', fieldKey: 'total', fieldType: 'text' }), fields)).toBeUndefined()
		expect(fieldCollision(resource({ type: 'field', name: 'New', fieldKey: 'new', fieldType: 'text' }), fields)).toBeUndefined()
	})

	it('summarizes what adding the template creates', () => {
		const resources = [resource({ key: 'a', type: 'field' }), resource({ key: 'b', type: 'field' }), resource({ key: 'c', type: 'folder' }), resource({ key: 'd', type: 'tag' })]
		expect(creationSummary(resources, { a: TEMPLATE_CREATE, b: TEMPLATE_CREATE, c: TEMPLATE_CREATE, d: 'tag-id' }, TEMPLATE_CREATE)).toEqual({ field: 2, folder: 1 })
	})
})

describe('template capabilities', () => {
	it('names every capability a library template needs, with its own icon', () => {
		const needed = sortCapabilities((catalog as { capabilities: string[] }[]).flatMap(item => item.capabilities))
		const labels = en.automations.templates.capabilities as Record<string, string>
		for (const id of needed) {
			const known = templateCapability(id)
			expect(known, `${id} needs an entry in templateCapabilities`).not.toBeNull()
			expect(labels[known!.key], `${id} needs a label at automations.templates.capabilities.${known!.key}`).toBeTruthy()
			expect(capabilityIcon(id)).not.toBe('i-lucide-plug')
		}
	})

	it('has a label for every listed capability', () => {
		const labels = en.automations.templates.capabilities as Record<string, string>
		expect(templateCapabilities.filter(c => !labels[c.key]).map(c => c.id)).toEqual([])
	})

	it('lists known capabilities in order, then others by id', () => {
		expect(sortCapabilities(['avenvail.immich.photos', 'zeta.thing', 'transcription', 'ai', 'acme.files', 'ai'])).toEqual(['ai', 'transcription', 'avenvail.immich.photos', 'acme.files', 'zeta.thing'])
	})
})
