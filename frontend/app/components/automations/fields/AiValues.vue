<template>
	<div ref="root" class="@container space-y-3" data-testid="ai-values">
		<AutomationsRowTable
			v-slot="{ row, index: i }"
			:rows="rows"
			:label="t('automations.ai.values.table')"
			:headers="[title('label'), title('type'), title('required'), title('description')]"
			header-class="@max-xl:sr-only @xl:grid-cols-[minmax(0,12rem)_9rem_5rem_minmax(0,1fr)_2rem]"
			row-class="grid-cols-[minmax(0,1fr)_9rem_2rem] @xl:grid-cols-[minmax(0,12rem)_9rem_5rem_minmax(0,1fr)_2rem] items-start"
			row-testid="value"
			:empty="t('automations.ai.values.empty')"
		>
			<div role="cell" class="min-w-0">
				<UInput
					:id="`${uid}-name-${i}`"
					:model-value="nameOf(row)"
					:data-value-index="i"
					:placeholder="t('automations.ai.values.namePlaceholder')"
					:aria-label="t('automations.ai.values.nameOf', { n: i + 1 })"
					:aria-invalid="!!rowError(i)"
					:color="rowError(i) ? 'error' : undefined"
					:highlight="!!rowError(i)"
					:disabled="ctx.readonly"
					maxlength="100"
					size="sm"
					class="w-full"
					data-testid="value-name"
					@update:model-value="rename(i, String($event))"
					@blur="settle(i)"
				/>
				<p v-if="rowError(i)" class="mt-1 text-meta text-error" data-testid="value-error">
					{{ rowError(i) }}
				</p>
			</div>
			<div role="cell">
				<USelect
					:id="`${uid}-type-${i}`"
					:model-value="row.type ?? 'text'"
					:items="types"
					:aria-label="t('automations.ai.values.typeOf', { name: nameOf(row) || t('automations.ai.values.untitled') })"
					:disabled="ctx.readonly"
					size="sm"
					class="w-full"
					data-testid="value-type"
					@update:model-value="patch(i, { type: String($event) })"
				/>
			</div>
			<div role="cell" class="flex items-center h-7 @max-xl:col-start-1 @max-xl:row-start-3">
				<UCheckbox
					:id="`${uid}-required-${i}`"
					:model-value="!!row.required"
					:label="title('required')"
					:ui="{ label: '@xl:sr-only' }"
					:aria-label="t('automations.ai.values.requiredOf', { name: nameOf(row) || t('automations.ai.values.untitled') })"
					:disabled="ctx.readonly"
					size="sm"
					data-testid="value-required"
					@update:model-value="patch(i, { required: $event === true ? true : undefined })"
				/>
			</div>
			<div role="cell" class="min-w-0 @max-xl:col-span-2 @max-xl:col-start-1 @max-xl:row-start-2">
				<UTextarea
					:id="`${uid}-description-${i}`"
					:model-value="row.description ?? ''"
					:rows="1"
					autoresize
					:maxrows="6"
					:placeholder="t('automations.ai.values.descriptionPlaceholder')"
					:aria-label="t('automations.ai.values.descriptionOf', { name: nameOf(row) || t('automations.ai.values.untitled') })"
					:disabled="ctx.readonly"
					maxlength="500"
					size="sm"
					class="w-full"
					data-testid="value-description"
					@update:model-value="patch(i, { description: String($event) || undefined })"
				/>
			</div>
			<div role="cell" class="@max-xl:row-start-1 @max-xl:col-start-3">
				<UButton
					v-if="!ctx.readonly"
					icon="i-lucide-trash-2"
					size="sm"
					color="neutral"
					variant="ghost"
					:aria-label="t('automations.ai.values.remove', { name: nameOf(row) || t('automations.ai.values.untitled') })"
					data-testid="value-remove"
					@click="remove(i)"
				/>
			</div>
		</AutomationsRowTable>
		<div v-if="!ctx.readonly && rows.length < max" class="flex flex-wrap items-center gap-2">
			<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="ghost" :label="t('automations.ai.values.add')" data-testid="value-add" @click="add()" />
			<UDropdownMenu v-if="fieldItems.length" :items="fieldItems" :content="{ align: 'start' }" :ui="{ content: 'max-h-72' }">
				<UButton icon="i-lucide-list-plus" size="sm" color="neutral" variant="ghost" :label="t('automations.ai.values.fromField')" trailing-icon="i-lucide-chevron-down" data-testid="value-from-field" />
			</UDropdownMenu>
		</div>
		<div v-if="preview.length" class="pt-2 space-y-1.5">
			<p class="text-xs font-medium text-muted">
				{{ t('automations.ai.values.preview') }}
			</p>
			<dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-sm" data-testid="value-preview">
				<template v-for="p in preview" :key="p.name">
					<dt class="text-muted">
						{{ p.name }}
					</dt>
					<dd class="text-default">
						{{ p.value }}
					</dd>
				</template>
			</dl>
		</div>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

interface Value { key: string, label?: string | null, type?: string, description?: string | null, required?: boolean }

const props = defineProps<{ schema: SettingSchema, path: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t, d } = useI18n()
const root = ref<HTMLElement | null>(null)
const uid = useId()
const catalogue = useWorkflowNodes()
const { fields, loaded, refresh } = useFields()
if (!loaded.value) refresh().catch(() => {})

const { rows, provisional, commit, focusRow, markProvisional, rekey, settle, resetTouched, rowError } = useNamedRows<Value>({
	model,
	stateKey: `ai-values:${ctx.value.stepId}`,
	keyOf: row => row.key,
	makeKey: keyOf,
	name: row => nameOf(row),
	requiredMessage: () => t('automations.ai.values.nameRequired'),
	duplicateMessage: () => t('automations.ai.values.duplicate'),
	issues: () => ctx.value.issues,
	path: () => props.path,
	root,
	inputAttribute: 'data-value-index',
})
const max = computed(() => props.schema.maxItems ?? 30)
const item = computed(() => props.schema.items as ObjectSchema | undefined)
const typeSchema = computed(() => item.value?.properties?.type)
const types = computed(() => (typeSchema.value?.enum ?? []).map(v => ({ label: typeLabel(v), value: v })))
const reserved = ['missing', 'ai']

function typeLabel(value: string) {
	return catalogue.enumLabel(ctx.value.node, [props.path.slice(1), 'type'], value)
}

function title(key: string) {
	const schema = item.value?.properties?.[key]
	return schema ? catalogue.settingTitle(ctx.value.node, [props.path.slice(1), key], schema) : key
}

function keyOf(text: string, except?: number): string {
	const words = text.normalize('NFKD').replace(/[̀-ͯ]/g, '').split(/[^a-zA-Z0-9]+/).filter(Boolean)
	const joined = words.map((w, i) => i === 0 ? w.charAt(0).toLowerCase() + w.slice(1) : w.charAt(0).toUpperCase() + w.slice(1)).join('').replace(/^[^a-z]+/, '')
	const base = (joined || 'value').slice(0, 36)
	const taken = new Set([...rows.value.filter((_, i) => i !== except).map(r => r.key), ...reserved])
	let key = base
	for (let n = 2; taken.has(key); n++) key = `${base}${n}`
	return key
}

const validKey = /^[a-z][a-zA-Z0-9]*$/

watch(rows, (list) => {
	if (ctx.value.readonly || list.every(r => r.key && validKey.test(r.key))) return
	const marked = new Set(provisional.value)
	const fixed: Value[] = []
	for (const r of list) {
		if (r.key && validKey.test(r.key)) {
			fixed.push(r)
			continue
		}
		const taken = new Set([...list, ...fixed].filter(o => o !== r).map(o => o.key).concat(reserved))
		const base = keyOf(r.label ?? '', -1)
		let key = base
		for (let n = 2; taken.has(key); n++) key = `${base}${n}`
		fixed.push({ ...r, key, type: r.type ?? 'text' })
		if (!r.label?.trim()) marked.add(key)
	}
	provisional.value = marked
	commit(fixed)
}, { immediate: true })

function nameOf(row: Value): string {
	return row.label?.trim() || (row.key && !provisional.value.has(row.key) ? humanizeKey(row.key) : '')
}

const fieldTypes: Record<string, string> = { number: 'number', date: 'date', boolean: 'boolean', list: 'text-list' }

function add(field?: FieldDefinition) {
	if (field) {
		commit([...rows.value, { key: keyOf(field.key), label: field.label, type: fieldTypes[field.type] ?? 'text' }])
		return
	}
	const key = keyOf('')
	markProvisional(key)
	const index = rows.value.length
	commit([...rows.value, { key, type: 'text' }])
	focusRow(index)
}

function patch(index: number, change: Partial<Value>) {
	commit(rows.value.map((r, i) => i === index ? { ...r, ...change } : r))
}

function rename(index: number, label: string) {
	patch(index, { key: rekey(index, label), label: label || undefined })
}

function remove(index: number) {
	resetTouched()
	commit(rows.value.filter((_, i) => i !== index))
}

const fieldItems = computed(() => fields.value
	.filter(f => !rows.value.some(r => r.key === f.key || r.label === f.label))
	.map(f => ({ label: f.label, icon: fieldTypeIcons[f.type], onSelect: () => add(f) })))

function sample(type: string | undefined) {
	switch (type) {
		case 'number': return '48.72'
		case 'integer': return '3'
		case 'boolean': return t('automations.ai.values.sampleYes')
		case 'date': return d(new Date(2026, 11, 1), { dateStyle: 'long' })
		case 'text-list': return t('automations.ai.values.sampleList')
		default: return t('automations.ai.values.sampleText')
	}
}

const preview = computed(() => rows.value.filter(r => nameOf(r)).map(r => ({ name: nameOf(r), value: sample(r.type) })))
</script>
