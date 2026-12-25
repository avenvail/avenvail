import type { ComputedRef, InjectionKey } from 'vue'

/** The time zone that a workflow's fixed dates are shown in. */
export const workflowZoneKey: InjectionKey<ComputedRef<string | undefined>> = Symbol('workflow-time-zone')

const isoDate = /^\d{4}-\d{2}-\d{2}T/

/** "purchaseDate" as "Purchase date". */
export function humanizeKey(key: string) {
	const words = key.replace(/[_-]+/g, ' ').replace(/([a-z0-9])([A-Z])/g, '$1 $2').trim().toLowerCase()
	return words.charAt(0).toUpperCase() + words.slice(1)
}

/** An output key such as "hasText" as "Has text"; names that aren't keys, such as field ids, stay as they are. */
export function friendlyKey(name: string) {
	return /^[a-z][\w-]*$/i.test(name) && !/^[\da-f]{8}-/i.test(name) ? humanizeKey(name) : name
}

/** What a list item calls itself: its label or name, or its key made readable. */
export function itemLabel(item: unknown) {
	if (!item || typeof item !== 'object') return typeof item === 'string' ? item : ''
	const o = item as Record<string, unknown>
	for (const k of ['label', 'name', 'title']) {
		if (typeof o[k] === 'string' && (o[k] as string).trim()) return (o[k] as string).trim()
	}
	return typeof o.key === 'string' && o.key ? humanizeKey(o.key) : ''
}

export function useStepSummary() {
	const { t, te } = useI18n()
	const catalogue = useWorkflowNodes()
	const { byId: tagsById, loaded: tagsLoaded, ensure: ensureTags } = useTags()
	const { path: folderPath, loaded: foldersLoaded, ensure: ensureFolders } = useFolders()
	const { byId: fieldsById, loaded: fieldsLoaded, ensure: ensureFields } = useFields()
	const timeZone = inject(workflowZoneKey, undefined)
	/** Names of a template's folders, tags and fields, by resource key, for steps that point at {"resource": key}. */
	let resourceNames: Record<string, string> = {}

	function resourceName(ref: unknown) {
		const key = (ref as { resource?: string } | null)?.resource
		return key ? resourceNames[key] ?? '' : ''
	}

	function load(refs: unknown, loaded: Ref<boolean>, ensure: () => Promise<void>) {
		const list = Array.isArray(refs) ? refs : [refs]
		if (!loaded.value && list.some(r => (r as { id?: string } | null)?.id)) ensure().catch(() => {})
	}

	function field(name: string) {
		const key = `automations.fields.${name}`
		return te(key) ? t(key) : friendlyKey(name)
	}

	/** A value's own name: its translated key, an output's label, a field's label, or its key made readable. */
	function choiceName(choice: ValueChoice) {
		const key = `automations.fields.${choice.label}`
		if (te(key)) return t(key)
		return choice.title || (choice.path.startsWith('subject.fields.') ? choice.label : friendlyKey(choice.label))
	}

	function names(path: string, from: number, choices?: ValueChoice[]) {
		const parts = path.split('.')
		return parts.slice(from).map((part, i) => {
			const at = parts.slice(0, from + i + 1).join('.')
			const choice = choices && findChoice(choices, at)
			return choice ? choiceName(choice) : field(fileEmailLabel(at) ?? part)
		})
	}

	function refText(path: string, sourceLabel: (source: string) => string, choices?: ValueChoice[]) {
		const parts = path.split('.')
		if (parts[0] === 'steps') return [sourceLabel(parts[1] ?? ''), ...names(path, 2, choices)].join(' › ')
		if (parts[0] === 'subject' || parts[0] === 'trigger') return names(path, 1, choices).join(' › ')
		return names(path, 0, choices).join(' › ')
	}

	/** A reference with its source, such as "Resize › Content" or "Trigger › File › Width". */
	function refLabel(path: string, sourceLabel: (source: string) => string, choices?: ValueChoice[]) {
		const parts = path.split('.')
		if (parts[0] === 'steps') return [sourceLabel(parts[1] ?? ''), ...names(path, 2, choices)].join(' › ')
		if (parts[0] === 'trigger' || parts[0] === 'subject') return [sourceLabel(parts[0]), ...names(path, 1, choices)].join(' › ')
		return [sourceLabel(parts[0] ?? ''), ...names(path, 1, choices)].join(' › ')
	}

	function templateText(template: string) {
		return template.replace(/\{\{\s*([\w.]+)[^}]*\}\}/g, (_, path: string) => `{${field(fileEmailLabel(path) ?? path.split('.').pop() ?? path)}}`)
	}

	function value(v: unknown, sourceLabel: (source: string) => string, choices?: ValueChoice[]): string {
		if (v === undefined || v === null || v === '') return ''
		if (isRefBinding(v)) return refText(v.ref, sourceLabel, choices)
		if (isTemplate(v)) return templateText(v.template)
		if (Array.isArray(v)) return v.map(x => value(x, sourceLabel, choices)).filter(Boolean).join(', ')
		if (typeof v === 'object') return ''
		return typeof v === 'string' && v.includes('{{') ? templateText(v) : String(v)
	}

	function tagName(ref: unknown) {
		return resourceName(ref) || tagsById.value.get((ref as { id?: string } | null)?.id ?? '')?.name || ''
	}

	function tags(list: unknown) {
		load(list, tagsLoaded, ensureTags)
		return Array.isArray(list) ? list.map(tagName).filter(Boolean) : []
	}

	function folder(ref: unknown) {
		load(ref, foldersLoaded, ensureFolders)
		const id = (ref as { id?: string } | null)?.id
		return resourceName(ref) || (id ? folderPath(id).map(f => f.name).join('/') : '')
	}

	/** "Same folder as the original file" when the folder setting is set to that, else empty. */
	function originalFolder(node: NodeItem | undefined, schema: SettingSchema | undefined, settings: Record<string, unknown>) {
		const key = schema?.['x-editor'] === 'folder' ? schema['x-editor-with']?.[0] : undefined
		const title = key && settings[key] === true ? node?.settings?.properties?.[key] : undefined
		return key && title ? catalogue.settingTitle(node, [key], title) : ''
	}

	/** True when a step points at a folder or tag whose name isn't known: still loading, or deleted. */
	function unnamedFolder(ref: unknown) {
		return Boolean((ref as { id?: string } | null)?.id) && !folder(ref)
	}

	function unnamedTags(list: unknown) {
		return Array.isArray(list) && tags(list).length < list.length
	}

	function duration(iso: unknown) {
		if (typeof iso !== 'string') return ''
		const parts = durationParts(iso)
		if (!parts) return iso
		return (Object.entries(parts) as [DurationUnit, number][]).filter(([, n]) => n > 0).map(([unit, n]) => t(`automations.summary.${unit}`, n)).join(' ')
	}

	function joined(items: string[], max = 3) {
		if (items.length <= max) return items.join(', ')
		return t('automations.summary.more', { items: items.slice(0, max).join(', '), n: items.length - max })
	}

	/** A date alone or a time without an offset as written, and an instant in the workflow's time zone. Text the browser can't place stays as it is. */
	function dateText(v: string) {
		const { input } = waitInputTime(v, timeZone?.value ?? accountTimeZone())
		const at = new Date(v.includes('T') ? `${input}Z` : `${v}T00:00Z`)
		return Number.isNaN(at.getTime()) ? v : at.toLocaleString(formatLocale(), { dateStyle: 'medium', timeStyle: v.includes('T') ? 'short' : undefined, timeZone: 'UTC' })
	}

	/** A fixed value as a summary quotes it: text in quotes, dates formatted, other values as they are. */
	function literal(v: unknown, sourceLabel: (source: string) => string, type?: ValueType, choices?: ValueChoice[]): string {
		if (isRefBinding(v) || isTemplate(v)) return value(v, sourceLabel, choices)
		if (typeof v === 'string') {
			if ((type === 'date-time' || isoDate.test(v)) && !Number.isNaN(Date.parse(v))) return dateText(v)
			return t('automations.conditions.quoted', { value: v })
		}
		if (typeof v === 'boolean') return t(`automations.conditions.${v}`)
		if (Array.isArray(v)) return v.map(x => literal(x, sourceLabel)).join(', ')
		return value(v, sourceLabel)
	}

	/** A condition as a sentence, such as "Extract text › Has text is true", or '' until it's complete. */
	function condition(r: ConditionRule, sourceLabel: (source: string) => string, type?: ValueType, choices?: ValueChoice[]): string {
		const operator = shownOperator(r)
		const blank = r.value === '' || (isTemplate(r.value) && r.value.template === '')
		const left = blank ? t('automations.conditions.emptyText') : value(r.value, sourceLabel, choices)
		if (!left || !operator) return ''
		const dates = type === 'date-time' || (type === undefined && typeof r.operand === 'string' && isoDate.test(r.operand))
		const phraseKey = dates && te(`automations.conditions.datePhrases.${operator}`) ? `automations.conditions.datePhrases.${operator}` : `automations.conditions.phrases.${operator}`
		const phrase = te(phraseKey) ? t(phraseKey) : operator
		if (!needsOperand(operator)) return `${left} ${phrase}`
		if (r.operand === undefined || r.operand === null || r.operand === '') return r.operand === '' ? `${left} ${phrase} ${t('automations.conditions.emptyText')}` : ''
		return `${left} ${phrase} ${literal(r.operand, sourceLabel, type, choices)}`
	}

	/** A short, human summary of what a step is set to do, or '' when there's nothing useful to say. */
	function summarize(step: StepDefinition, sourceLabel: (source: string) => string, resources: Record<string, string> = {}): string {
		resourceNames = resources
		const node = catalogue.find(step.type)
		const s = (step.settings ?? {}) as Record<string, unknown>
		switch (node?.id) {
			case 'avenvail.core.manual':
				return t('automations.summary.manual')
			case 'avenvail.core.file-uploaded':
			case 'avenvail.core.file-processed': {
				const types = Array.isArray(s.mimeTypes) && s.mimeTypes.length ? joined((s.mimeTypes as string[]).map(v => fileTypeLabel(t, v))) : t('automations.summary.anyFile')
				if (unnamedFolder(s.folder)) return ''
				const where = folder(s.folder)
				return where ? t('automations.summary.inFolder', { what: types, folder: where }) : types
			}
			case 'avenvail.core.paste-saved': {
				const kinds = s.kind === 'code' ? t('automations.summary.codePastes') : s.kind === 'text' ? t('automations.summary.textPastes') : t('automations.summary.anyPaste')
				if (unnamedFolder(s.folder)) return ''
				const where = folder(s.folder)
				return where ? t('automations.summary.inFolder', { what: kinds, folder: where }) : kinds
			}
			case 'avenvail.core.tag-added':
				if (unnamedTags(s.tags)) return ''
				return joined(tags(s.tags)) || t('automations.summary.anyTag')
			case 'avenvail.core.upload-quarantined':
				return Array.isArray(s.mimeTypes) && s.mimeTypes.length ? joined((s.mimeTypes as string[]).map(v => fileTypeLabel(t, v))) : t('automations.summary.anyUpload')
			case 'avenvail.core.condition': {
				const rules = Array.isArray(s.rules) ? (s.rules as ConditionRule[]).map(r => condition(r, sourceLabel)).filter(Boolean) : []
				if (!rules.length) return ''
				const glue = s.match === 'any' ? t('automations.summary.or') : t('automations.summary.and')
				return rules.length > 2 ? t('automations.summary.more', { items: rules[0], n: rules.length - 1 }) : rules.join(` ${glue} `)
			}
			case 'avenvail.core.switch': {
				const on = value(s.value, sourceLabel)
				return on ? t('automations.summary.switch', { value: on }) : ''
			}
			case 'avenvail.core.set-values':
				return Array.isArray(s.values) ? joined((s.values as { name?: string }[]).map(v => v.name ?? '').filter(Boolean)) : ''
			case 'avenvail.core.generate-value': {
				const kind = (s.kind as string | undefined) ?? 'text'
				if (kind === 'number') return t('automations.summary.range', { min: value(s.min ?? 1, sourceLabel), max: value(s.max ?? 100, sourceLabel) })
				if (kind === 'uuid') return catalogue.choiceLabel(node, ['version'], { value: s.version ?? 'random', label: '' })
				if (kind === 'pick') return value(s.choices, sourceLabel)
				const characters = catalogue.enumLabel(node, ['characters'], (s.characters as string | undefined) ?? 'letters-and-digits')
				return t('automations.summary.randomText', { n: value(s.length ?? 12, sourceLabel), characters })
			}
			case 'avenvail.core.rename': {
				const name = value(s.name, sourceLabel)
				return name ? t('automations.summary.to', { value: name }) : ''
			}
			case 'avenvail.core.add-tags':
			case 'avenvail.core.remove-tags': {
				const names = [...tags(s.tags), value(s.names, sourceLabel)].filter(Boolean)
				return joined(names)
			}
			case 'avenvail.core.move-to-folder': {
				const original = originalFolder(node, node?.settings?.properties?.folder, s)
				if (!original && unnamedFolder(s.folder)) return ''
				const base = original || folder(s.folder)
				const sub = value(s.createPath, sourceLabel)
				const target = [base, sub].filter(Boolean).join('/')
				return t('automations.summary.to', { value: target || t('automations.summary.allFiles') })
			}
			case 'avenvail.core.set-field': {
				load(s.field, fieldsLoaded, ensureFields)
				const id = (s.field as { id?: string } | null)?.id
				return resourceName(s.field) || (id ? fieldsById.value.get(id)?.label ?? '' : '')
			}
			case 'avenvail.core.create-share': {
				const life = duration(s.expiresIn)
				return life ? t('automations.summary.expires', { duration: life }) : t('automations.summary.noExpiry')
			}
			case 'avenvail.core.wait': {
				const life = duration(s.duration)
				if (life) return t('automations.summary.for', { duration: life })
				const until = typeof s.until === 'string' ? literal(s.until, sourceLabel, 'date-time') : value(s.until, sourceLabel)
				return until ? t('automations.summary.until', { value: until }) : ''
			}
			case 'avenvail.core.stop':
				return value(s.reason, sourceLabel)
		}
		const flagged = Object.entries(node?.settings.properties ?? {}).filter(([, schema]) => schema['x-summary'])
		if (flagged.length) {
			const parts = flagged.map(([key, schema]) => {
				const v = s[key]
				const choice = node && schema['x-choices']?.find(c => c.value === v)
				if (choice) return catalogue.choiceLabel(node, [key], choice)
				if (schema['x-type'] === 'duration' && typeof v === 'string') return duration(v)
				return Array.isArray(v) && v.some(x => x && typeof x === 'object') ? joined(v.map(itemLabel).filter(Boolean)) : value(v, sourceLabel)
			}).filter(Boolean)
			if (parts.length) return parts.join(' · ')
		}
		const required = node?.settings.required ?? []
		for (const key of required) {
			const text = value(s[key], sourceLabel)
			if (text) return text
		}
		return ''
	}

	const connections = useConnections()

	function count(key: string, n: number, label: string) {
		const known = `automations.inspector.summary.count.${key}`
		return te(known) ? t(known, n) : t('automations.inspector.summary.items', { label, n })
	}

	/** What a collapsed section holds, such as "3 tags" or "Never expires". */
	function sectionSummary(node: NodeItem, fields: SettingEntry[], settings: Record<string, unknown>, sourceLabel: (source: string) => string): string {
		const properties = node.settings.properties ?? {}
		const visible = fields.filter(([, schema]) => isVisible(schema, settings, properties))
		const gates = new Set(visible.map(([, schema]) => schema['x-visible-when']?.setting).filter(Boolean))
		const configured = fields.some(([key, schema]) => isConfigured(settings[key], schema)
			|| (schema['x-editor-with'] ?? []).some(k => isConfigured(settings[k], properties[k] ?? schema)))
		const parts: string[] = []
		for (const [key, schema] of visible) {
			const v = settings[key]
			const label = catalogue.settingTitle(node, [key], schema)
			if (schema['x-editor'] === 'tags') {
				const names = settings[schema['x-editor-with']?.[0] ?? '']
				const n = (Array.isArray(v) ? v.length : 0) + (Array.isArray(names) ? names.length : 0)
				if (n) parts.push(count('tags', n, label))
				if (isRefBinding(names)) parts.push(t('automations.inspector.summary.fromStep'))
				continue
			}
			if (gates.has(key)) continue
			const original = originalFolder(node, schema, settings)
			if (original) {
				parts.push(original)
				continue
			}
			if (!isConfigured(v, schema)) {
				const placeholder = configured ? placeholderFor(schema, settings, properties) : undefined
				if (placeholder) parts.push(catalogue.settingPlaceholder(node, [key], placeholder, settings))
				continue
			}
			if (isRefBinding(v) || isTemplate(v)) parts.push(value(v, sourceLabel))
			else if (Array.isArray(v)) parts.push(count(key, v.length, label))
			else if (schema['x-choices']) {
				const choice = schema['x-choices'].find(c => JSON.stringify(c.value) === JSON.stringify(v))
				if (choice) parts.push(catalogue.choiceLabel(node, [key], choice))
			}
			else if (schema.enum) parts.push(catalogue.enumLabel(node, [key], String(v)))
			else if (schema['x-type'] === 'boolean') parts.push(v ? label : t('automations.inspector.summary.off', { label }))
			else if (schema['x-type'] === 'duration') parts.push(`${label} ${duration(v)}`.trim())
			else if (schema['x-type'] === 'folder') parts.push(folder(v))
			else if (schema['x-type'] === 'connection') parts.push(connections.byId.value.get((v as { id?: string }).id ?? '')?.name ?? '')
			else if (typeof v !== 'object') parts.push(value(v, sourceLabel))
		}
		return joined(parts.filter(Boolean))
	}

	return { summarize, sectionSummary, refText, refLabel, choiceName, value, literal, condition, duration, tags, folder, joined, field, originalFolder }
}
