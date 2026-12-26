import type * as Api from '~/api/generated'
import { normalizeText, textWords } from './textMatch'

export type TemplateInput = Api.InputItem
export type TemplateCategory = NonNullable<Api.TemplateItem['category']>
export type TemplateStatus = 'ready' | 'setup' | 'unavailable'
export type TemplateInputValue = string | number | boolean | null

export const templateCategories: { id: TemplateCategory, icon: string }[] = [
	{ id: 'file-organization', icon: 'i-lucide-folder-tree' },
	{ id: 'document-processing', icon: 'i-lucide-file-text' },
	{ id: 'image-processing', icon: 'i-lucide-image' },
	{ id: 'video-and-audio', icon: 'i-lucide-clapperboard' },
	{ id: 'notifications', icon: 'i-lucide-bell' },
	{ id: 'search', icon: 'i-lucide-search' },
	{ id: 'maintenance', icon: 'i-lucide-wrench' },
]

/**
 * What templates can need, as the server lists them, in the order they're shown. Every capability a library template
 * needs must be here with a label under automations.templates.capabilities.<key>.
 */
export const templateCapabilities: { id: string, key: string, icon: string }[] = [
	{ id: 'ai', key: 'ai', icon: 'i-lucide-sparkles' },
	{ id: 'ocr', key: 'ocr', icon: 'i-lucide-scan-text' },
	{ id: 'transcription', key: 'transcription', icon: 'i-lucide-audio-lines' },
	{ id: 'notification', key: 'notification', icon: 'i-lucide-bell' },
	{ id: 'email', key: 'email', icon: 'i-lucide-mail' },
	{ id: 'inbox', key: 'inbox', icon: 'i-lucide-mail-open' },
	{ id: 'http', key: 'http', icon: 'i-lucide-globe' },
	{ id: 'avenvail.webdav.files', key: 'webdav', icon: 'i-lucide-hard-drive' },
	{ id: 'avenvail.s3.objects', key: 's3', icon: 'i-lucide-cloud' },
	{ id: 'avenvail.paperless.documents', key: 'paperless', icon: 'i-simple-icons-paperlessngx' },
	{ id: 'avenvail.immich.photos', key: 'immich', icon: 'i-simple-icons-immich' },
	{ id: 'avenvail.homeassistant.api', key: 'homeassistant', icon: 'i-simple-icons-homeassistant' },
]

export function templateCapability(id: string) {
	return templateCapabilities.find(c => c.id === id) ?? null
}

export function capabilityIcon(capability: string) {
	return templateCapability(capability)?.icon ?? 'i-lucide-plug'
}

/** Known capabilities in their listed order, then any others by id. */
export function sortCapabilities(ids: Iterable<string>) {
	const rank = (id: string) => {
		const i = templateCapabilities.findIndex(c => c.id === id)
		return i < 0 ? templateCapabilities.length : i
	}
	return [...new Set(ids)].sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))
}

export function templateIcon(item: Pick<Api.TemplateItem, 'icon'>) {
	return item.icon ? `i-lucide-${item.icon}` : 'i-lucide-layout-template'
}

/**
 * Unavailable when its plugin is off or its steps are missing, which only an administrator can change. Needs setup when a
 * required connection has nothing that fits yet, which can be fixed while adding it.
 */
export function templateStatus(item: Pick<Api.TemplateItem, 'available' | 'resources'>, hasConnection: (resource: Api.ResourceItem) => boolean): TemplateStatus {
	if (!item.available) return 'unavailable'
	return item.resources.some(r => r.type === 'connection' && r.required && !hasConnection(r)) ? 'setup' : 'ready'
}

export interface TemplateFilters {
	query: string
	category: TemplateCategory | null
	capabilities: string[]
	status: TemplateStatus | null
}

/** The templates that match every filter. Text matches the name, description and keywords, every typed word somewhere. */
export function filterTemplates<T extends Api.TemplateItem>(items: readonly T[], filters: TemplateFilters, statusOf: (item: T) => TemplateStatus) {
	const words = textWords(filters.query)
	return items.filter((item) => {
		if (filters.category && item.category !== filters.category) return false
		if (filters.capabilities.some(c => !item.capabilities.includes(c))) return false
		if (filters.status && statusOf(item) !== filters.status) return false
		if (!words.length) return true
		const haystack = textWords([item.name, item.description ?? '', ...item.keywords].join(' '))
		return words.every(word => haystack.some(h => h.startsWith(word)) || normalizeText(item.name).includes(word))
	})
}

export function categoryCounts(items: readonly Api.TemplateItem[]) {
	const counts = new Map<TemplateCategory, number>()
	for (const item of items) {
		if (item.category) counts.set(item.category, (counts.get(item.category) ?? 0) + 1)
	}
	return counts
}

export function inputDefaults(inputs: readonly TemplateInput[]): Record<string, TemplateInputValue> {
	return Object.fromEntries(inputs.map(i => [i.key, (i.default as TemplateInputValue | undefined) ?? (i.type === 'boolean' ? false : null)]))
}

function isEmpty(input: TemplateInput, value: TemplateInputValue | undefined) {
	return value === null || value === undefined || (input.type === 'text' && typeof value === 'string' && !value.trim())
}

export type InputProblem
	= | { code: 'required' }
		| { code: 'tooLong', max: number }
		| { code: 'notNumber' }
		| { code: 'notWhole' }
		| { code: 'tooSmall', min: number }
		| { code: 'tooLarge', max: number }
		| { code: 'notOption' }

/** The same checks the server makes when the template is added. */
export function inputProblem(input: TemplateInput, value: TemplateInputValue | undefined): InputProblem | null {
	if (isEmpty(input, value)) return input.required ? { code: 'required' } : null
	switch (input.type) {
		case 'text': {
			const max = input.maxLength ?? 2000
			return String(value).length > max ? { code: 'tooLong', max } : null
		}
		case 'number': {
			if (typeof value !== 'number' || !Number.isFinite(value)) return { code: 'notNumber' }
			if (input.integer && !Number.isInteger(value)) return { code: 'notWhole' }
			if (input.min !== null && value < input.min) return { code: 'tooSmall', min: input.min }
			if (input.max !== null && value > input.max) return { code: 'tooLarge', max: input.max }
			return null
		}
		case 'boolean':
			return null
		default:
			return (input.options ?? []).some(o => o.value === value) ? null : { code: 'notOption' }
	}
}

/** The import request's inputs: trimmed text, the other values as they are, and null for empty ones, which clears a default. */
export function inputValues(inputs: readonly TemplateInput[], values: Record<string, TemplateInputValue | undefined>) {
	return Object.fromEntries(inputs.map((i) => {
		const value = values[i.key]
		if (isEmpty(i, value)) return [i.key, null]
		return [i.key, i.type === 'text' && typeof value === 'string' ? value.trim() : value]
	}))
}

const compatibleFieldTypes: Record<string, string[]> = {
	text: ['text', 'long-text'],
}

/** Whether an existing field can hold the template field's values. */
export function fieldFits(resource: Pick<Api.ResourceItem, 'fieldType' | 'fieldOptions'>, field: { type: string, options?: readonly string[] | null }) {
	const type = resource.fieldType ?? 'text'
	if (!(compatibleFieldTypes[type] ?? [type]).includes(field.type)) return false
	return type !== 'choice' || (resource.fieldOptions ?? []).every(o => (field.options ?? []).includes(o))
}

/** An existing field that holds the template field's key but can't take its values, so a new one gets another key. */
export function fieldCollision<F extends { key: string, type: string, options?: readonly string[] | null }>(resource: Api.ResourceItem, fields: readonly F[]) {
	const field = resource.fieldKey ? fields.find(f => f.key === resource.fieldKey) : undefined
	return field && !fieldFits(resource, field) ? field : undefined
}

/** An existing field that can hold the template field's values: the same key, or the same name and a compatible type. */
export function matchingField<F extends { id: string, key: string, label: string, type: string, options?: readonly string[] | null }>(resource: Api.ResourceItem, fields: readonly F[]) {
	const fits = (f: F) => fieldFits(resource, f)
	const byKey = resource.fieldKey ? fields.find(f => f.key === resource.fieldKey) : undefined
	if (byKey) return fits(byKey) ? byKey : undefined
	const name = normalizeText(resource.name)
	return fields.find(f => normalizeText(f.label) === name && fits(f))
}

/** What adding the template creates, by resource type, from the choices made. */
export function creationSummary(resources: readonly Api.ResourceItem[], choices: Record<string, string | undefined>, create: string) {
	const counts: Partial<Record<Api.ResourceItem['type'], number>> = {}
	for (const r of resources) {
		if (choices[r.key] === create) counts[r.type] = (counts[r.type] ?? 0) + 1
	}
	return counts
}
