import type * as Api from '~/api/generated'
import type { DemoStore } from './store'
import catalog from '../../../workflow-library/catalog.json'
import { ensureTag } from './library'
import { Problem } from './http'
import { fieldFits } from '~/utils/workflowTemplates'

export interface LibraryResource { key: string, type: 'connection' | 'folder' | 'tag' | 'field', name: string, required?: boolean, fieldKey?: string, fieldType?: string, fieldOptions?: string[] }
export interface LibraryTemplate { id?: string, name: string, resources?: LibraryResource[], inputs?: { key: string, default?: unknown }[], definition: unknown, layout?: Api.JsonNode }

const files = import.meta.glob<LibraryTemplate>('../../../workflow-library/*/template.json', { eager: true, import: 'default' })

/** The official templates from the repository's workflow-library folder, by id: the same ones the server offers. */
export const libraryTemplates = new Map(Object.values(files).filter(t => t.id).map(t => [t.id!, t]))

/**
 * What the server lists for those templates, including what each connection needs. A backend test regenerates it
 * (UPDATE_WORKFLOW_CATALOG=1) and fails when it no longer matches the library.
 */
export const templateCatalog = catalog as unknown as Api.TemplateItem[]

function fieldKey(value: string) {
	return value.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
}

/** Like the server's import: `{ id }` uses an existing one, `{ create: true }` reuses one with that name (a field only when it can hold the values) or creates it. */
function createResource(store: DemoStore, resource: LibraryResource): string | null {
	switch (resource.type) {
		case 'folder': {
			const existing = store.liveFolders().find(f => f.parentId === null && f.name.toLowerCase() === resource.name.toLowerCase())
			if (existing) return existing.id
			const folder = { id: store.id(), parentId: null, name: resource.name, createdAt: store.now(), revision: 1, trashedAt: null }
			store.state.folders.push(folder)
			store.changed('folders.changed', { folderIds: [folder.id] })
			return folder.id
		}
		case 'tag':
			return ensureTag(store, resource.name).id
		case 'field': {
			const wanted = resource.fieldKey ?? fieldKey(resource.name)
			const template = { fieldType: resource.fieldType ?? null, fieldOptions: resource.fieldOptions ?? null }
			let key = wanted
			for (let n = 2; ; n++) {
				const existing = store.state.fields.find(f => f.key === key)
				if (!existing) break
				if (fieldFits(template, existing)) return existing.id
				key = `${wanted}-${n}`
			}
			const type = (resource.fieldType ?? 'text') as Api.FieldItem['type']
			const field = { id: store.id(), key, label: resource.name, type, options: resource.fieldOptions ?? [], showOnShares: false, searchable: type !== 'link', pluginId: null, createdAt: store.now() }
			store.state.fields.push(field)
			store.changed('fields.changed')
			return field.id
		}
		default:
			return null
	}
}

/** The resources the trigger's settings use, such as the folder it watches, as the server finds them. */
export function triggerResources(template: LibraryTemplate): Set<string> {
	const keys = new Set<string>()
	const visit = (value: unknown) => {
		if (Array.isArray(value)) value.forEach(visit)
		else if (value && typeof value === 'object') {
			const entries = Object.entries(value)
			if (entries.length === 1 && entries[0]![0] === 'resource' && typeof entries[0]![1] === 'string') keys.add(entries[0]![1])
			else entries.forEach(([, v]) => visit(v))
		}
	}
	visit((template.definition as { trigger?: { settings?: unknown } } | undefined)?.trigger?.settings)
	return keys
}

export function chosenResources(store: DemoStore, template: LibraryTemplate, chosen: Record<string, unknown>): Record<string, unknown> {
	const limits = triggerResources(template)
	const given = (key: string) => {
		const value = chosen[key] as { id?: string, create?: boolean } | null | undefined
		return !!(value?.id || value?.create)
	}
	const needed = (template.resources ?? []).find(r => r.required !== false && limits.has(r.key) && !given(r.key))
	if (needed) {
		throw new Problem(400, 'template_resource_required', `Choose ${needed.type === 'connection' ? '' : 'or create '}a ${needed.type} for “${needed.name}”. The workflow's trigger needs it, so it can't be left empty.`, { key: needed.key })
	}
	const bound: Record<string, unknown> = {}
	for (const resource of template.resources ?? []) {
		const value = chosen[resource.key] as { id?: string, create?: boolean } | null | undefined
		if (value?.id) bound[resource.key] = { id: value.id }
		else if (value?.create) {
			const id = createResource(store, resource)
			if (id) bound[resource.key] = { id }
		}
	}
	return bound
}
