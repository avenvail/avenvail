<template>
	<div ref="root" class="@container space-y-3" data-testid="ai-categories">
		<AutomationsRowTable
			v-slot="{ row, index: i }"
			:rows="rows"
			:label="title('label', t('automations.ai.categories.name'))"
			:headers="[title('label', t('automations.ai.categories.name')), title('description', t('automations.ai.categories.description'))]"
			header-class="@max-lg:sr-only @lg:grid-cols-[minmax(0,14rem)_minmax(0,1fr)_2rem]"
			row-class="grid-cols-[minmax(0,1fr)_2rem] @lg:grid-cols-[minmax(0,14rem)_minmax(0,1fr)_2rem]"
			row-testid="category"
			:empty="t('automations.ai.categories.empty')"
		>
			<div role="cell" class="min-w-0">
				<UInput
					:id="`${uid}-name-${i}`"
					:model-value="row.label"
					:data-category-index="i"
					:placeholder="t('automations.ai.categories.namePlaceholder')"
					:aria-label="t('automations.ai.categories.nameOf', { n: i + 1 })"
					:aria-invalid="!!rowError(i)"
					:color="rowError(i) ? 'error' : undefined"
					:highlight="!!rowError(i)"
					:disabled="ctx.readonly"
					maxlength="100"
					size="sm"
					class="w-full"
					data-testid="category-name"
					@update:model-value="rename(i, String($event))"
					@blur="settle(i)"
				/>
				<p v-if="rowError(i)" class="mt-1 text-meta text-error" data-testid="category-error">
					{{ rowError(i) }}
				</p>
			</div>
			<div role="cell" class="min-w-0 @max-lg:col-start-1 @max-lg:row-start-2">
				<UTextarea
					:id="`${uid}-description-${i}`"
					:model-value="row.description ?? ''"
					:rows="1"
					autoresize
					:placeholder="t('automations.ai.categories.descriptionPlaceholder')"
					:aria-label="t('automations.ai.categories.descriptionOf', { name: nameOf(row) })"
					:disabled="ctx.readonly"
					maxlength="500"
					size="sm"
					class="w-full"
					data-testid="category-description"
					@update:model-value="describe(i, String($event))"
				/>
			</div>
			<div role="cell" class="@max-lg:row-start-1 @max-lg:col-start-2">
				<UDropdownMenu v-if="!ctx.readonly" :items="rowActions(i)" :content="{ align: 'end' }">
					<UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.ai.categories.rowActions', { name: nameOf(row) })" data-testid="category-actions" />
				</UDropdownMenu>
			</div>
		</AutomationsRowTable>
		<UButton
			v-if="!ctx.readonly && rows.length < max"
			icon="i-lucide-plus"
			size="sm"
			color="neutral"
			variant="ghost"
			:label="t('automations.ai.categories.add')"
			data-testid="category-add"
			@click="add"
		/>
		<UCheckbox
			v-if="noMatchKey && noMatchSchema"
			:id="`${uid}-no-match`"
			:model-value="allowNoMatch"
			:label="catalogue.settingTitle(ctx.node, [noMatchKey], noMatchSchema)"
			:disabled="ctx.readonly"
			data-testid="category-no-match"
			@update:model-value="setNoMatch"
		/>
		<div v-if="example" class="pt-2 space-y-1.5" data-testid="category-explain">
			<p class="text-xs font-medium text-muted">
				{{ t('automations.ai.categories.exampleTitle') }}
			</p>
			<dl class="grid grid-cols-[auto_auto_1fr] items-baseline gap-x-2 gap-y-1 text-sm">
				<dt class="text-muted">
					{{ t(`automations.ai.categories.exampleInput.${inputKind}`, { text: example.description?.trim() || example.label.trim() }) }}
				</dt>
				<UIcon name="i-lucide-arrow-right" class="size-3.5 text-dimmed self-center" aria-hidden="true" />
				<dd class="text-highlighted">
					{{ example.label.trim() }}
				</dd>
				<template v-if="allowNoMatch">
					<dt class="text-muted">
						{{ t('automations.ai.categories.exampleOther') }}
					</dt>
					<UIcon name="i-lucide-arrow-right" class="size-3.5 text-dimmed self-center" aria-hidden="true" />
					<dd class="text-highlighted">
						{{ t('automations.ai.categories.noMatch') }}
					</dd>
				</template>
			</dl>
		</div>

		<AppConfirmDialog
			:open="!!confirming"
			:title="t('automations.ai.categories.removeTitle', { name: confirming ? nameOf(rows[confirming.index]!) : '' })"
			:description="t('automations.ai.categories.removeUsed', { steps: confirming?.steps.join(', ') ?? '' })"
			:confirm-label="t('automations.ai.categories.removeItem')"
			confirm-testid="category-remove-confirm"
			@update:open="!$event && (confirming = null)"
			@confirm="confirming && remove(confirming.index, true)"
		/>
	</div>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import type { FieldContext } from '../SettingField.vue'

interface Category { id: string, label: string, description?: string | null }

const props = defineProps<{ schema: SettingSchema, path: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const root = ref<HTMLElement | null>(null)
const uid = useId()
const catalogue = useWorkflowNodes()

const { rows, provisional, commit, focusRow, markProvisional, rekey, settle, resetTouched, rowError } = useNamedRows<Category>({
	model,
	stateKey: `ai-categories:${ctx.value.stepId}`,
	keyOf: row => row.id,
	makeKey: uniqueId,
	name: row => row.label?.trim() ?? '',
	requiredMessage: () => t('automations.ai.categories.nameRequired'),
	duplicateMessage: () => t('automations.ai.categories.duplicate'),
	issues: () => ctx.value.issues,
	path: () => props.path,
	root,
	inputAttribute: 'data-category-index',
})
const max = computed(() => props.schema.maxItems ?? 50)
const noMatchKey = computed(() => props.schema['x-editor-with']?.[0])
const noMatchSchema = computed(() => noMatchKey.value ? ctx.value.node?.settings.properties?.[noMatchKey.value] : undefined)
const allowNoMatch = computed(() => noMatchKey.value ? ctx.value.settings[noMatchKey.value] !== false : false)
const item = computed(() => props.schema.items as ObjectSchema | undefined)

function title(key: string, fallback: string) {
	const schema = item.value?.properties?.[key]
	return schema ? catalogue.settingTitle(ctx.value.node, [props.path.slice(1), key], schema) : fallback
}

function slugOf(name: string) {
	const base = name.normalize('NFKD').replace(/[̀-ͯ]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40)
	return base || 'category'
}

function uniqueId(name: string, except?: number): string {
	const taken = new Set(rows.value.filter((_, i) => i !== except).map(r => r.id))
	const base = slugOf(name)
	let id = base
	for (let n = 2; taken.has(id); n++) id = `${base}-${n}`
	return id
}

const validId = /^[a-z0-9][a-z0-9_-]*$/

watch(rows, (list) => {
	if (ctx.value.readonly || list.every(r => r.id && validId.test(r.id) && r.id.length <= 50)) return
	const fixed: Category[] = []
	const marked = new Set(provisional.value)
	for (const r of list) {
		if (r.id && validId.test(r.id) && r.id.length <= 50) {
			fixed.push(r)
			continue
		}
		const base = slugOf(r.label ?? '')
		let id = base
		for (let n = 2; [...list, ...fixed].some(o => o !== r && o.id === id); n++) id = `${base}-${n}`
		fixed.push({ ...r, id, label: r.label ?? '' })
		marked.add(id)
	}
	provisional.value = marked
	commit(fixed)
}, { immediate: true })

function add() {
	const id = uniqueId('')
	markProvisional(id)
	const index = rows.value.length
	commit([...rows.value, { id, label: '' }])
	focusRow(index)
}

function rename(index: number, label: string) {
	const id = rekey(index, label)
	commit(rows.value.map((r, i) => i === index ? { ...r, id, label } : r))
}

function describe(index: number, description: string) {
	commit(rows.value.map((r, i) => i === index ? { ...r, description: description || undefined } : r))
}

const confirming = ref<{ index: number, steps: string[] } | null>(null)

function usedBy(row: Category) {
	if (!ctx.value.usages || provisional.value.has(row.id)) return []
	const steps = [...ctx.value.usages('category', row.id), ...(row.label ? ctx.value.usages('label', row.label) : [])]
	return [...new Set(steps)]
}

function remove(index: number, confirmed = false) {
	const row = rows.value[index]
	if (!row) return
	const steps = confirmed ? [] : usedBy(row)
	if (steps.length) {
		confirming.value = { index, steps }
		return
	}
	confirming.value = null
	resetTouched()
	commit(rows.value.filter((_, i) => i !== index))
}

function move(index: number, by: number) {
	const next = [...rows.value]
	const [row] = next.splice(index, 1)
	next.splice(index + by, 0, row!)
	resetTouched()
	commit(next)
	focusRow(index + by)
}

function nameOf(row: Category) {
	return row.label?.trim() || t('automations.ai.categories.untitled')
}

function rowActions(index: number): DropdownMenuItem[][] {
	return [[
		{ label: t('automations.ai.categories.up'), icon: 'i-lucide-arrow-up', disabled: index === 0, onSelect: () => move(index, -1) },
		{ label: t('automations.ai.categories.down'), icon: 'i-lucide-arrow-down', disabled: index === rows.value.length - 1, onSelect: () => move(index, 1) },
	], [
		{ label: t('automations.ai.categories.removeItem'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => remove(index) },
	]]
}

function setNoMatch(value: boolean | 'indeterminate') {
	if (noMatchKey.value) ctx.value.update(noMatchKey.value, value === true)
}

const inputKind = computed(() => {
	const props = Object.entries(ctx.value.node?.settings.properties ?? {})
	const image = props.some(([key, s]) => s['x-editor'] === 'ai-image' && ctx.value.settings[key] != null)
	const text = props.some(([key, s]) => s['x-type'] === 'text' && ctx.value.settings[key] != null)
	return image && !text ? 'image' : text && !image ? 'text' : 'content'
})
const example = computed(() => rows.value.find(r => r.label?.trim()))
</script>
