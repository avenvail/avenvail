import type { FieldContext } from '../components/automations/SettingField.vue'

export interface StepFormProps {
	step: StepDefinition
	node: NodeItem | undefined
	trigger: boolean
	choices: ValueChoice[]
	issues: ValidationIssue[]
	suggested: Set<string>
	readonly: boolean
	workflowKind: string
	sourceLabel: (source: string) => string
	sourceIcon: (source: string) => string | undefined
	usages?: (output: string, value: string) => string[]
	strict?: boolean
	renameBranch?: (from: string, to: string, stillUsed: boolean) => void
}

export interface StepFormEvents {
	change: () => void
	unsuggest: (path: string) => void
	touch: (path: string) => void
}

export type StepForm = ReturnType<typeof useStepForm>

function isRuleList(schema: SettingSchema) {
	const item = (schema.items as ObjectSchema | undefined)?.properties
	return schema['x-type'] === 'list' && !!item?.value && !!item.operator
}

function isCaseList(schema: SettingSchema) {
	const item = (schema.items as ObjectSchema | undefined)?.properties
	return schema['x-type'] === 'list' && !!item?.value && !!item.port
}

const wideEditors = new Set(['ai-categories', 'ai-values', 'structured-output', 'tags'])

/** Whether a setting needs a whole row in a two-column layout. */
export function spansRow(schema: SettingSchema) {
	const type = schema['x-type']
	return !!schema['x-multiline'] || type === 'list' || type === 'object' || wideEditors.has(schema['x-editor'] ?? '')
}

/** The settings form of one step, shared by the inspector and the larger editor. Both edit the same draft. */
export function useStepForm(props: StepFormProps, events: StepFormEvents) {
	const { t } = useI18n()
	const catalogue = useWorkflowNodes()
	const { sectionSummary } = useStepSummary()

	function update(key: string, value: unknown) {
		if (value === undefined) delete props.step.settings[key]
		else props.step.settings[key] = value
		events.change()
	}

	function setOnError(value: OnError) {
		if (value === 'fail') delete props.step.onError
		else props.step.onError = value
		events.change()
	}

	const ctx = computed<FieldContext>(() => ({
		node: props.node,
		stepId: props.step.id,
		choices: props.choices,
		issues: props.issues,
		suggested: props.suggested,
		readonly: props.readonly,
		bindable: !props.trigger,
		settings: props.step.settings,
		workflowKind: props.workflowKind,
		sourceLabel: props.sourceLabel,
		sourceIcon: props.sourceIcon,
		usages: props.usages,
		strict: !!props.strict,
		renameBranch: props.renameBranch,
		unsuggest: events.unsuggest,
		touch: events.touch,
		update,
	}))
	provide('workflow-field', ctx)

	const properties = computed(() => props.node?.settings.properties ?? {})
	const required = computed(() => new Set(props.node?.settings.required ?? []))
	const ruleKey = computed(() => Object.entries(properties.value).find(([, schema]) => !schema['x-advanced'] && isRuleList(schema))?.[0])
	const matchSchema = computed(() => ruleKey.value ? properties.value.match : undefined)
	const caseKey = computed(() => properties.value.value ? Object.entries(properties.value).find(([, schema]) => !schema['x-advanced'] && isCaseList(schema))?.[0] : undefined)
	const builderKeys = computed(() => new Set([ruleKey.value, matchSchema.value && 'match', caseKey.value, caseKey.value && 'value'].filter(Boolean)))
	const sections = computed(() => {
		if (!props.node) return []
		return inspectorSections(props.node).map(section => ({
			...section,
			fields: section.fields.filter(([key]) => !builderKeys.value.has(key)),
		}))
	})

	function offered(key: string, schema: SettingSchema) {
		const choices = schema['x-choices']
		if (!choices) return true
		const value = JSON.stringify(props.step.settings[key] ?? schema.default ?? null)
		const available = choices.filter(c => !c.workflowKind || c.workflowKind === props.workflowKind)
		return available.length > 1 || !available.some(c => JSON.stringify(c.value) === value)
	}

	function visible(fields: SettingEntry[]) {
		return fields.filter(([key, schema]) => isVisible(schema, props.step.settings, properties.value) && offered(key, schema))
	}

	function hideLabel(section: InspectorSection, key: string, schema: SettingSchema) {
		if (!section.group) return false
		const shown = visible(section.fields)
		if (shown[0]?.[0] !== key) return false
		return shown.length === 1 || catalogue.settingTitle(props.node, [key], schema) === catalogue.groupLabel(props.node, section.group)
	}

	function keysOf(fields: SettingEntry[]) {
		return fields.flatMap(([key, schema]) => [key, ...(schema['x-editor-with'] ?? [])])
	}

	function touches(path: string | null | undefined, keys: string[]) {
		return !!path && keys.some(k => path === `/${k}` || path.startsWith(`/${k}/`))
	}

	function fieldIssues(fields: SettingEntry[]) {
		const keys = keysOf(fields)
		return props.issues.filter(i => i.severity === 'error' && touches(i.path, keys)).length
	}

	function configured(fields: SettingEntry[]) {
		return fields.some(([key, schema]) => isConfigured(props.step.settings[key], schema) || (schema['x-editor-with'] ?? []).some(k => isConfigured(props.step.settings[k], properties.value[k] ?? schema)))
	}

	function sectionTitle(section: InspectorSection) {
		if (section.group) return catalogue.groupLabel(props.node, section.group)
		return section.kind === 'input' ? t('automations.inspector.sections.input') : ''
	}

	function sectionName(section: InspectorSection) {
		return sectionTitle(section) || t('automations.inspector.sections.main')
	}

	function summary(section: InspectorSection) {
		if (!props.node) return ''
		const text = sectionSummary(props.node, section.fields, props.step.settings, props.sourceLabel)
		return text || (section.group ? catalogue.groupEmpty(props.node, section.group) : '')
	}

	/** Whether the larger editor shows the section on its Advanced tab. */
	function isAdvanced(section: InspectorSection) {
		return section.kind === 'advanced' || !!section.group?.advanced
	}

	/** The section that holds a setting path, such as /categories/0/label. */
	function sectionOf(path: string | null | undefined) {
		if (!path) return undefined
		if (ruleKey.value && (touches(path, [ruleKey.value]) || (matchSchema.value && touches(path, ['match'])))) return 'rules'
		if (caseKey.value && touches(path, [caseKey.value, 'value'])) return 'cases'
		if (path === '/onError') return 'advanced'
		return sections.value.find(s => touches(path, keysOf(s.fields)))?.id
	}

	const stepIssues = computed(() => props.issues.filter(i => !i.path || i.path === '/type' || i.path === '/onError' || i.path.startsWith('/edges')))
	const external = computed(() => !!props.node && !props.trigger && (props.node.externalMutation || props.node.externalProcessing))
	const surface = computed(() => props.trigger ? 'inline' : props.node?.surface ?? 'inline')

	return {
		ctx,
		update,
		setOnError,
		properties,
		required,
		ruleKey,
		matchSchema,
		caseKey,
		sections,
		visible,
		hideLabel,
		keysOf,
		fieldIssues,
		configured,
		sectionTitle,
		sectionName,
		summary,
		isAdvanced,
		sectionOf,
		stepIssues,
		external,
		surface,
	}
}
