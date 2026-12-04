import type { FieldType, FieldValue } from '../composables/useApi'

export const fieldTypes: FieldType[] = ['text', 'long-text', 'number', 'date', 'boolean', 'choice', 'list', 'link']

export const searchableFieldTypes: FieldType[] = ['text', 'long-text', 'choice', 'list', 'link']

export const fieldTypeIcons: Record<FieldType, string> = {
	'text': 'i-lucide-type',
	'long-text': 'i-lucide-align-left',
	'number': 'i-lucide-hash',
	'date': 'i-lucide-calendar',
	'boolean': 'i-lucide-toggle-left',
	'choice': 'i-lucide-circle-dot',
	'list': 'i-lucide-list',
	'link': 'i-lucide-link',
}

export function isEmptyFieldValue(value: FieldValue | undefined): boolean {
	return value === null || value === undefined || value === '' || (Array.isArray(value) && value.length === 0)
}
