<template>
	<UFormField
		:label="label"
		:required="required"
		:error="error"
		:size="size"
		:name="path"
		:ui="{
			root: aligned ? '@paired/settings:row-span-2 @paired/settings:grid @paired/settings:grid-cols-1 @paired/settings:grid-rows-subgrid' : undefined,
			wrapper: aligned ? 'self-end' : undefined,
			container: hideLabel ? '' : 'mt-1',
			label: hideLabel ? 'sr-only' : 'inline-flex items-center gap-1',
		}"
		:data-testid="`setting-${path}`"
		:data-issue="error ? 'error' : warning ? 'warning' : undefined"
		@focusout="leave"
	>
		<template #label>
			<span>{{ label }}</span>
			<UTooltip v-if="help" :text="help" :content="{ side: 'top', align: 'start' }" :ui="{ content: 'py-1.5' }">
				<UIcon name="i-lucide-circle-help" class="size-3.5 text-dimmed" />
			</UTooltip>
		</template>
		<template v-if="suggested || headerControls || labeledModes" #hint>
			<span class="inline-flex items-center gap-0.5">
				<AutomationsValueModeTabs
					v-if="labeledModes"
					:modes="modes"
					:mode="mode"
					:raw="raw"
					:name="label"
					:literal-label="literalLabel"
					@select="setMode"
					@raw="setRaw"
				/>
				<UBadge v-if="suggested" color="neutral" variant="subtle" size="sm" icon="i-lucide-sparkles" class="me-1">
					{{ t('automations.values.suggested') }}
				</UBadge>
				<template v-if="headerControls">
					<AutomationsValueModeMenu
						v-if="modes.length > 1 && !ctx.readonly && !labeledModes"
						:modes="modes"
						:mode="mode"
						:raw="raw"
						:name="label"
						:literal-label="literalLabel"
						size="xs"
						@select="setMode"
						@raw="setRaw"
					/>
					<AppIconButton
						:tooltip="rawValue ? t('automations.template.visualToggle') : t('automations.template.sourceToggle')"
						icon="i-lucide-code"
						size="xs"
						:variant="rawValue ? 'soft' : 'ghost'"
						:active="rawValue"
						:aria-pressed="rawValue"
						:label="t('automations.template.sourceToggle')"
						class="text-muted"
						data-testid="template-source-toggle"
						@click="rawValue = !rawValue"
					/>
					<AppIconButton
						icon="i-lucide-maximize-2"
						size="xs"
						:label="t('automations.template.expand')"
						class="text-muted"
						data-testid="template-expand"
						@click="templateField?.expand()"
					/>
				</template>
			</span>
		</template>
		<span v-if="help" :id="helpId" class="sr-only">{{ help }}</span>

		<div class="flex items-start gap-1.5">
			<AutomationsValueModeMenu
				v-if="modes.length > 1 && !ctx.readonly && !headerControls && !labeledModes"
				:modes="modes"
				:mode="mode"
				:raw="raw"
				:name="label"
				:literal-label="literalLabel"
				:size="size"
				@select="setMode"
				@raw="setRaw"
			/>
			<div class="flex-1 min-w-0">
				<AutomationsFieldsAiImage
					v-if="editor === 'ai-image'"
					ref="refPicker"
					v-model="refPath"
					:raw="raw"
					:size="size"
					:describedby="describedby"
					:field-id="fieldId"
					:accepts="schema['x-accepts']"
				/>
				<AutomationsValueRef
					v-else-if="mode === 'ref'"
					:id="fieldId"
					ref="refPicker"
					v-model="refPath"
					:want="type"
					:accepts="schema['x-accepts']"
					:choices="ctx.choices"
					:source-label="ctx.sourceLabel"
					:source-icon="ctx.sourceIcon"
					:raw="raw"
					:disabled="ctx.readonly"
					:size="size"
					:placeholder="placeholder"
					:describedby="describedby"
					:detailed="labeled"
				/>

				<TimeZoneSelect
					v-else-if="ctx.scheduleZone && path === '/timeZone' && ctx.node?.id === 'avenvail.core.schedule'"
					:id="fieldId"
					:model-value="ctx.scheduleZone.value"
					inherit="workflow"
					:inherit-zone="ctx.timeZone"
					:disabled="ctx.readonly"
					:aria-describedby="describedby"
					@update:model-value="ctx.scheduleZone.set"
				/>
				<AutomationsTemplateField
					v-else-if="textEditor"
					:id="fieldId"
					ref="templateField"
					v-model="textValue"
					v-model:source="rawValue"
					:choices="ctx.choices"
					:source-label="ctx.sourceLabel"
					:source-icon="ctx.sourceIcon"
					:multiline="!!schema['x-multiline']"
					:placeholder="placeholder"
					:disabled="ctx.readonly"
					:describedby="describedby"
					:label="label"
					:invalid="!!error"
					:format="mode === 'template' || formattedLiteral ? textFormat : 'plain'"
					:tokens="mode === 'template'"
					:max-length="schema.maxLength"
					:notice="formatNotice"
				/>

				<template v-else>
					<AutomationsFieldsTags v-if="editor === 'tags'" :id="fieldId" v-model="model" :schema="schema" :path="path" :placeholder="placeholder" />
					<AppFileTypesInput v-else-if="editor === 'file-types'" :id="fieldId" v-model="listValue" :max="maxItems" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" />
					<AutomationsFieldsOcrLanguages v-else-if="editor === 'ocr-languages'" :id="fieldId" v-model="model" :siblings="siblingValues" />
					<AutomationsFieldsAiModel v-else-if="editor === 'ai-model'" :id="fieldId" v-model="model" :schema="schema" :placeholder="placeholder" :siblings="siblingValues" />
					<AutomationsFieldsAiCategories v-else-if="editor === 'ai-categories' && type === 'list'" v-model="model" :schema="schema" :path="path" />
					<AutomationsFieldsAiValues v-else-if="editor === 'ai-values' && type === 'list'" v-model="model" :schema="schema" :path="path" />
					<AutomationsFieldsStructuredOutput v-else-if="editor === 'structured-output' && type === 'list'" v-model="model" :schema="schema" :names="names" :path="path" :required="required" />
					<AutomationsFieldsDateOrTime v-else-if="editor === 'date' && type === 'date-time'" :id="fieldId" v-model="dayValue" date-only :clearable="!required" :describedby="describedby" :disabled="ctx.readonly" :size="size" />
					<AutomationsFieldsDateOrTime v-else-if="editor === 'date-or-time'" :id="fieldId" :model-value="model as string | undefined" :clearable="!required" :describedby="describedby" :disabled="ctx.readonly" :size="size" @update:model-value="set" />
					<AutomationsFieldsConnectionOptions v-else-if="schema['x-connection-options']" :id="fieldId" :model-value="model" :options="schema['x-connection-options']" :siblings="siblingValues" :multiple="type === 'string-list'" :max="maxItems" :clearable="!required" :describedby="describedby" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" @update:model-value="set" />
					<URadioGroup v-else-if="choiceItems.length > 1" :id="fieldId" v-model="choiceValue" :items="choiceItems" :disabled="ctx.readonly" variant="list" :size="size" :aria-describedby="describedby" data-testid="setting-choices" />
					<p v-else-if="choiceItems.length === 1" class="text-sm text-default py-1">
						{{ choiceItems[0]!.label }}
					</p>
					<USelect v-else-if="schema.enum" :id="fieldId" :model-value="(model as string | undefined) ?? (schema.default as string | undefined)" :items="enumItems" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" @update:model-value="set" />
					<UFieldGroup v-else-if="type === 'boolean' && labeled" :id="fieldId" role="group" :aria-label="label" :size="size" :aria-describedby="describedby" data-testid="boolean-choice">
						<UButton
							v-for="option in [true, false]"
							:key="String(option)"
							:label="t(`automations.conditions.${option}Label`)"
							color="neutral"
							:variant="model === option ? 'soft' : 'outline'"
							:class="model === option ? 'text-highlighted' : 'text-muted'"
							:aria-pressed="model === option"
							:disabled="ctx.readonly"
							:data-testid="`boolean-${option}`"
							@click="set(option)"
						/>
					</UFieldGroup>
					<USwitch v-else-if="type === 'boolean'" :id="fieldId" v-model="boolValue" :disabled="ctx.readonly" :size="size" :aria-describedby="describedby" class="py-1" />
					<UInputNumber v-else-if="type === 'number'" :id="fieldId" v-model="numberValue" :min="schema.minimum" :max="schema.maximum" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" />
					<AutomationsFieldsDateOrTime v-else-if="type === 'date-time'" :id="fieldId" ref="exactDate" :model-value="dateValue || undefined" time-required :clearable="!required" :describedby="describedby" :disabled="ctx.readonly" :size="size" @update:model-value="dateValue = $event ?? ''" />
					<AutomationsFieldsDuration v-else-if="type === 'duration'" :id="fieldId" v-model="literalText" :placeholder="placeholder" :default-unit="schema['x-unit']" :disabled="ctx.readonly" :size="size" />
					<USelectMenu v-else-if="tokenPicker" :id="fieldId" v-model="listValue" :items="tokenItems" value-key="value" multiple :placeholder="t('automations.values.chooseTokens')" :disabled="ctx.readonly" class="w-full" />
					<UInputTags v-else-if="type === 'string-list'" :id="fieldId" v-model="listValue" :max="maxItems" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" />
					<AutomationsFieldsFolder v-else-if="type === 'folder'" :id="fieldId" v-model="model" :schema="schema" :placeholder="placeholder" :size="size" />
					<USelectMenu v-else-if="type === 'field'" :id="fieldId" v-model="idValue" :items="fieldItems" value-key="value" :placeholder="placeholder ?? t('automations.values.chooseField')" :disabled="ctx.readonly" :size="size" class="w-full">
						<template #empty>
							<NuxtLink to="/settings/fields" class="text-sm text-muted hover:text-highlighted">
								{{ t('automations.values.noFields') }}
							</NuxtLink>
						</template>
					</USelectMenu>
					<AutomationsFieldsConnection v-else-if="type === 'connection'" :id="fieldId" v-model="model" :schema="schema" :placeholder="placeholder" :size="size" :siblings="siblingValues" />
					<USelectMenu v-else-if="type === 'tag'" :id="fieldId" v-model="idValue" :items="tagItems" value-key="value" :placeholder="placeholder ?? t('automations.values.chooseTag')" :disabled="ctx.readonly" :size="size" class="w-full" />
					<div v-else-if="type === 'file'" class="flex items-center gap-1.5 h-8 text-sm text-default">
						<UIcon name="i-lucide-file" class="size-4 text-muted" />
						{{ t('automations.values.runFile') }}
					</div>
					<USelectMenu v-else-if="item?.['x-type'] === 'tag'" :id="fieldId" v-model="idsValue" :items="tagItems" value-key="value" multiple :placeholder="placeholder ?? t('automations.values.chooseTags')" :disabled="ctx.readonly" :size="size" class="w-full" />
					<UInputTags v-else-if="item" :id="fieldId" v-model="listValue" :max="maxItems" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" />
					<AutomationsFieldsFieldWrites v-else-if="fieldWrites" v-model="model" :schema="schema" :names="names" :path="path" :required="required" />
					<AutomationsFieldsCollection v-else-if="type === 'list'" v-model="model" :schema="schema" :names="names" :path="path" :required="required" :label="label" />
					<div v-else-if="type === 'object'" class="space-y-3 border-s border-default ps-3">
						<AutomationsSettingField
							v-for="[key, child] in Object.entries(schema.properties ?? {})"
							:key="key"
							:model-value="objectValue[key]"
							:schema="child"
							:name="key"
							:names="[...names, key]"
							:path="pointer(path, key)"
							:required="schema.required?.includes(key)"
							:siblings="objectValue"
							compact
							@update:model-value="updateObject(key, $event)"
						/>
					</div>
					<UInput v-else-if="type === 'any'" :id="fieldId" v-model="anyText" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" @blur="typeAnyText" />
					<UTextarea v-else-if="schema['x-multiline']" :id="fieldId" v-model="literalText" :maxlength="schema.maxLength" :placeholder="placeholder" autoresize :disabled="ctx.readonly" :size="size" class="w-full" />
					<UInput v-else :id="fieldId" v-model="literalText" :maxlength="schema.maxLength" :placeholder="placeholder" :disabled="ctx.readonly" :size="size" class="w-full" />
				</template>
			</div>
		</div>
		<p v-if="inputTime && mode === 'literal'" :id="zoneHintId" class="mt-2 text-sm text-muted" data-testid="date-zone">
			{{ t('automations.dateZone', { zone: inputZone }) }}
			<span v-if="inputTime.offset">({{ inputTime.offset }})</span>
		</p>
		<p v-if="warning && !error" class="mt-1 text-sm text-warning flex items-start gap-1">
			<UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0 mt-0.5" />
			<span>{{ warning }}</span>
		</p>
	</UFormField>
</template>

<script setup lang="ts">
import type { ValueMode } from './ValueModeMenu.vue'
import * as Api from '~/api/generated'

const numberText = /^-?\d+(\.\d+)?$/

export interface FieldContext {
	node: NodeItem | undefined
	stepId: string
	choices: ValueChoice[]
	issues: ValidationIssue[]
	suggested: Set<string>
	readonly: boolean
	bindable: boolean
	settings: Record<string, unknown>
	workflowKind: string
	/** The workflow's time zone, which reads saved instants as days. UTC when unset. */
	timeZone?: string
	scheduleZone?: { value: string | null, set: (zone: string | null) => void }
	sourceLabel: (source: string) => string
	sourceIcon: (source: string) => string | undefined
	usages?: (output: string, value: string) => string[]
	/** True once the person tried to publish or test, so unfinished settings show as problems. */
	strict?: boolean
	/** Moves the step's connections from one branch name to another. */
	renameBranch?: (from: string, to: string, stillUsed: boolean) => void
	unsuggest: (path: string) => void
	touch: (path: string) => void
	update: (key: string, value: unknown) => void
}

const props = defineProps<{
	schema: SettingSchema
	name: string
	names: string[]
	path: string
	required?: boolean
	compact?: boolean
	label?: string
	preferReference?: boolean
	autoOpen?: boolean
	hideLabel?: boolean
	/** Shares a row with another setting: lines the label and input up with the other setting's. */
	aligned?: boolean
	siblings?: Record<string, unknown>
	/** Shows how the value is set as labeled buttons instead of an icon menu, and a picked value's type. */
	labeled?: boolean
	/** Overrides the schema's type, for settings whose type depends on another, such as a condition's comparison value. */
	valueType?: ValueType
}>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const { fields, ensure: ensureFields } = useFields()
const { tags, ensure: ensureTags } = useTags()
const rawPreference = useRawExpressions()
const connections = useConnections()

const type = computed(() => props.valueType ?? props.schema['x-type'])
const editor = computed(() => props.schema['x-editor'])
const bindable = computed(() => ctx.value.bindable && !!props.schema['x-bindable'])
const refOnly = computed(() => type.value === 'content' || type.value === 'attachment' || type.value === 'working-attachment')
const chosenMode = ref<ValueMode | null>(null)
const raw = ref(rawPreference.value)
const mode = computed<ValueMode>(() => {
	if (refOnly.value) return 'ref'
	if (isRefBinding(model.value)) return 'ref'
	if (isTemplate(model.value)) return 'template'
	if (model.value !== undefined) return 'literal'
	return chosenMode.value ?? (props.preferReference && bindable.value ? 'ref' : 'literal')
})
const label = computed(() => props.label ?? catalogue.settingTitle(ctx.value.node, props.names, props.schema))
const help = computed(() => catalogue.settingDescription(ctx.value.node, props.names, props.schema))
const siblingValues = computed(() => props.siblings ?? ctx.value.settings)
const placeholder = computed(() => {
	const text = placeholderFor(props.schema, siblingValues.value, props.names.length === 1 ? ctx.value.node?.settings.properties : undefined)
	return text ? catalogue.settingPlaceholder(ctx.value.node, props.names, text, siblingValues.value) : undefined
})
const modelChecks = new Set(['model_feature_unsupported', 'model_feature_unknown'])
const issues = computed(() => ctx.value.issues.filter(i => !modelChecks.has(i.code) && (i.path === props.path || (i.path?.startsWith(`${props.path}/`) && !hasChildren.value))))
const error = computed(() => rejectedMessage.value ?? issues.value.find(i => i.severity === 'error')?.message)
const warning = computed(() => issues.value.find(i => i.severity === 'warning')?.message)
const suggested = computed(() => ctx.value.suggested.has(props.path))
const hasChildren = computed(() => type.value === 'object' || (type.value === 'list' && !scalarItem(props.schema)))
const fieldId = useId()
const helpId = useId()

const modes = computed<ValueMode[]>(() => {
	if (refOnly.value) return ['ref']
	if (!bindable.value) return ['literal']
	return ['literal', 'ref', ...(type.value === 'string' || type.value === 'any' || type.value === 'text' ? ['template' as const] : [])]
})

const labeledModes = computed(() => !!props.labeled && modes.value.length > 1 && !ctx.value.readonly)
const literalLabel = computed(() => type.value === 'file' ? t('automations.values.runFile') : undefined)

if (type.value === 'field') ensureFields().catch(() => {})
if (type.value === 'tag' || (type.value === 'list' && scalarItem(props.schema)?.['x-type'] === 'tag')) ensureTags().catch(() => {})

const tokenPicker = computed(() => ctx.value.node?.id === 'avenvail.core.file-received' && props.name === 'tokens')
const tokenItems = ref<{ label: string, value: string }[]>([])
if (tokenPicker.value) {
	Api.listTokens()
		.then(({ data: list }) => { tokenItems.value = list.filter(tk => !tk.revokedAt && tk.scopes.includes('upload:create')).map(tk => ({ label: tk.name, value: tk.id })) })
		.catch(() => {})
}

function set(value: unknown) {
	ctx.value.unsuggest(props.path)
	ctx.value.touch(props.path)
	rejected.value = undefined
	model.value = value === '' || value === undefined || (Array.isArray(value) && value.length === 0 && !props.required) ? undefined : value
}

function setMode(next: ValueMode) {
	if (next === mode.value) return
	const previous = model.value
	chosenMode.value = next
	if (next === 'template') model.value = { template: typeof previous === 'string' ? previous : '' }
	else set(undefined)
	if (next === 'ref') setTimeout(() => refPicker.value?.open(), 50)
	ctx.value.unsuggest(props.path)
}

function setRaw(value: boolean) {
	raw.value = value
	rawPreference.value = value
}

const refPicker = ref<{ open: () => void } | null>(null)
onMounted(() => {
	if (props.autoOpen && mode.value === 'ref' && model.value === undefined) setTimeout(() => refPicker.value?.open(), 50)
})
const refPath = computed({
	get: () => isRefBinding(model.value) ? model.value.ref : '',
	set: (v: string) => {
		ctx.value.unsuggest(props.path)
		if (!v) chosenMode.value = 'ref'
		model.value = v ? { ref: v } : undefined
	},
})

if (props.schema['x-format-when']) connections.ensure().catch(() => {})
const formatConnection = computed(() => {
	const when = props.schema['x-format-when']
	const id = when ? (siblingValues.value[when.connection] as { id?: string } | undefined)?.id : undefined
	return id ? connections.byId.value.get(id) : undefined
})
const textFormat = computed<TextFormat>(() => {
	const format = props.schema['x-format'] ?? 'plain'
	const when = props.schema['x-format-when']
	if (!when || !formatConnection.value) return format
	return Object.values(formatConnection.value.features).some(list => list.includes(when.feature)) ? format : 'plain'
})
const formatNotice = computed(() => props.schema['x-format'] && props.schema['x-format'] !== textFormat.value && formatConnection.value
	? t('automations.template.plainFallback', { connection: formatConnection.value.name })
	: undefined)
const formattedLiteral = computed(() => mode.value === 'literal' && (type.value === 'string' || type.value === 'text') && !!props.schema['x-format'] && props.schema['x-format'] !== 'plain' && !props.schema.enum && !props.schema['x-choices']?.length && !editor.value)
const textEditor = computed(() => mode.value === 'template' || formattedLiteral.value)
const headerControls = computed(() => textEditor.value && !!props.schema['x-multiline'] && !props.hideLabel)
const templateField = ref<{ expand: () => void } | null>(null)

const templateText = computed({
	get: () => isTemplate(model.value) ? model.value.template : '',
	set: (v: string) => { model.value = { template: v } },
})
const textValue = computed({
	get: () => mode.value === 'template' ? templateText.value : literalText.value,
	set: (v: string) => {
		if (mode.value === 'template') templateText.value = v
		else literalText.value = v
	},
})
const literalSource = ref(false)
const rawValue = computed({
	get: () => formattedLiteral.value ? literalSource.value : raw.value,
	set: (v: boolean) => {
		if (formattedLiteral.value) literalSource.value = v
		else setRaw(v)
	},
})

const choices = computed(() => (props.schema['x-choices'] ?? [])
	.map((choice, index) => ({ choice, key: String(index) }))
	.filter(({ choice: c }) => !c.workflowKind || c.workflowKind === ctx.value.workflowKind || JSON.stringify(c.value) === JSON.stringify(model.value)))
const choiceItems = computed(() => choices.value
	.map(({ choice: c, key }) => ({ value: key, label: catalogue.choiceLabel(ctx.value.node, props.names, c), description: catalogue.choiceHelp(ctx.value.node, props.names, c) })))
const choiceValue = computed({
	get: () => {
		const current = JSON.stringify(model.value ?? props.schema.default ?? null)
		return choices.value.find(({ choice }) => JSON.stringify(choice.value) === current)?.key
	},
	set: (v: string | undefined) => {
		const match = choices.value.find(({ key }) => key === v)
		if (match) set(match.choice.value)
	},
})
const enumItems = computed(() => (props.schema.enum ?? []).map(v => ({ label: catalogue.enumLabel(ctx.value.node, props.names, v), value: v })))
const tagItems = computed(() => tags.value.map(tag => ({ label: tag.name, value: tag.id })))
const fieldItems = computed(() => fields.value.map(f => ({ label: f.label, value: f.id })))

const literalText = computed({
	get: () => model.value === undefined || model.value === null ? '' : String(model.value),
	set: (v: string) => set(v),
})

const anyText = computed({
	get: () => model.value === undefined || model.value === null ? '' : typeof model.value === 'object' ? JSON.stringify(model.value) : String(model.value),
	set: (v: string) => set(v),
})

/** Typed numbers and true or false become those values once the person leaves the field, not while they type. */
function typeAnyText() {
	if (typeof model.value !== 'string') return
	const trimmed = model.value.trim()
	if (numberText.test(trimmed)) set(Number(trimmed))
	else if (trimmed === 'true' || trimmed === 'false') set(trimmed === 'true')
}

const numberValue = computed({
	get: () => typeof model.value === 'number' ? model.value : undefined,
	set: (v: number | undefined | null) => set(v ?? undefined),
})

const boolValue = computed({
	get: () => typeof model.value === 'boolean' ? model.value : props.schema.default === true,
	set: (v: boolean) => set(v),
})

const zoneHintId = useId()
const inputZone = computed(() => ctx.value.timeZone ?? 'UTC')
const inputTime = computed(() => type.value === 'date-time' && !editor.value
	? waitInputTime(typeof model.value === 'string' ? model.value : '', inputZone.value)
	: null)

const dateValue = computed({
	get: () => rejected.value ?? inputTime.value?.input ?? '',
	// Wait until keeps the clock reading, so a skipped time can be flagged. Comparisons store the instant.
	set: (v: string) => {
		const value = !v || ctx.value.node?.id === 'avenvail.core.wait' || hasOffset(v) ? v : instantFromLocalInput(v, inputZone.value)
		if (value === undefined) rejected.value = v
		else set(value)
	},
})

/** A date that can't be saved. It stays in the input with a message, and the setting keeps its last value. */
const rejected = ref<string>()
const rejectedMessage = computed(() => {
	if (rejected.value === undefined) return undefined
	const zone = inputZone.value
	if (!browserKnows(zone)) return t('timeZones.unknownZone', { zone })
	return waitInputTime(rejected.value, zone).gap
		? t('timeZones.skippedTime', { time: rejected.value.replace('T', ' '), zone })
		: t('timeZones.invalidTime')
})
watch([model, inputZone, type, editor], () => { rejected.value = undefined })

const incomplete = inject(incompleteInputsKey, null)
const exactDate = useTemplateRef<{ focus: () => void }>('exactDate')
const rejectedKey = Symbol('rejected-date')
watch(rejected, (v) => {
	if (v === undefined) incomplete?.delete(rejectedKey)
	else incomplete?.set(rejectedKey, () => exactDate.value?.focus())
})
onBeforeUnmount(() => incomplete?.delete(rejectedKey))

const dayValue = computed({
	get: () => typeof model.value === 'string' ? (savedDay(model.value) ?? model.value) : undefined,
	set: (v: string | undefined) => set(v),
})

/** The day a saved value names in the workflow's time zone, or in UTC when that zone isn't known, as the step reads it. */
function savedDay(value: string) {
	const zone = ctx.value.timeZone
	return ((zone ? calendarDate(value, zone) : null) ?? calendarDate(value, 'UTC'))?.toString()
}

const listValue = computed({
	get: () => Array.isArray(model.value) ? model.value as string[] : [],
	set: (v: string[]) => set(v),
})

const idValue = computed({
	get: () => (model.value as { id?: string } | undefined)?.id,
	set: (v: string | undefined) => set(v ? { id: v } : undefined),
})

const idsValue = computed({
	get: () => Array.isArray(model.value) ? (model.value as { id: string }[]).map(v => v?.id).filter(Boolean) : [],
	set: (v: string[]) => set(v.map(id => ({ id }))),
})

const item = computed(() => type.value === 'list' ? scalarItem(props.schema) : null)
const itemSchema = computed(() => props.schema.items as ObjectSchema | undefined)
const fieldWrites = computed(() => type.value === 'list' && !!itemSchema.value?.properties?.field && itemSchema.value.properties.field['x-type'] === 'field' && !!itemSchema.value.properties.value)
const objectValue = computed(() => (model.value && typeof model.value === 'object' && !Array.isArray(model.value) && mode.value === 'literal' ? model.value : {}) as Record<string, unknown>)

function updateObject(key: string, value: unknown) {
	const next = { ...objectValue.value }
	if (value === undefined) delete next[key]
	else next[key] = value
	model.value = Object.keys(next).length ? next : undefined
}

function leave(e: FocusEvent) {
	const field = e.currentTarget as HTMLElement
	if (!field.contains(e.relatedTarget as Node | null)) ctx.value.touch(props.path)
}

const maxItems = computed(() => props.schema.maxItems ?? 20)
const size = computed(() => props.compact ? 'sm' as const : 'md' as const)
const describedby = computed(() => [help.value && helpId, inputTime.value && mode.value === 'literal' && zoneHintId].filter(Boolean).join(' ') || undefined)
</script>
