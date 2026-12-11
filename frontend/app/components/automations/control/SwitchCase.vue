<template>
	<div class="@container rounded-lg border border-default p-3 space-y-3" :data-testid="`row-${path}-${index}`">
		<div class="flex items-start gap-2">
			<p class="flex-1 min-w-0 text-sm font-medium text-highlighted" data-testid="case-label">
				{{ t('automations.switch.numbered', { n: index + 1 }) }}
			</p>
			<AppIconButton icon="i-lucide-trash-2" size="xs" class="-me-1 -mt-0.5 text-muted" :label="t('automations.switch.remove', { n: index + 1 })" :disabled="ctx.readonly" data-testid="case-remove" @click="remove" />
		</div>
		<div class="grid gap-3 @md:grid-cols-2">
			<div>
				<AutomationsSettingField
					:model-value="item.value"
					:schema="valueSchema"
					:value-type="inputType"
					name="value"
					:names="[...names, 'value']"
					:path="at('value')"
					:label="t('automations.switch.equals')"
					labeled
					compact
					@update:model-value="set('value', $event)"
				/>
				<AutomationsControlProblem :text="problemText('value')" />
			</div>
			<UFormField
				:label="t('automations.switch.branch')"
				size="sm"
				:error="portError"
				:data-testid="`setting-${at('port')}`"
				:data-issue="portError ? 'error' : problemText('port') ? 'warning' : undefined"
			>
				<UInput
					v-model="branch"
					:placeholder="t('automations.switch.branchPlaceholder')"
					:disabled="ctx.readonly"
					maxlength="40"
					autocomplete="off"
					spellcheck="false"
					class="w-full"
					data-testid="case-branch"
					@blur="commit"
					@keydown.enter.prevent="commit"
				/>
				<AutomationsControlProblem :text="problemText('port')" />
			</UFormField>
		</div>
		<p v-if="shared" class="flex items-start gap-1.5 text-sm text-muted" data-testid="case-shared">
			<UIcon name="i-lucide-info" class="size-4 shrink-0 mt-0.5" />
			{{ t('automations.switch.shared', { branch: draftPort, n: shared }) }}
		</p>
		<p v-if="explanation" class="text-sm text-muted" data-testid="case-explanation">
			{{ explanation }}
		</p>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{
	cases: SwitchCase[]
	index: number
	path: string
	names: string[]
	itemSchema: ObjectSchema
	type: ValueType
	caseSensitive: boolean
}>()
const emit = defineEmits<{ update: [item: SwitchCase], remove: [] }>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t } = useI18n()
const { value: valueText, literal } = useStepSummary()

const item = computed(() => props.cases[props.index] ?? {})
const valueSchema = computed(() => props.itemSchema.properties?.value ?? { 'x-type': 'any' as const })
const inputType = computed(() => caseInputType(props.type))

const branch = ref(item.value.port ?? '')
watch(() => item.value.port, (port) => {
	if (branchSlug(branch.value) !== (port ?? '')) branch.value = port ?? ''
})
const draftPort = computed(() => branchSlug(branch.value))
const draftCases = computed(() => props.cases.map((c, i) => i === props.index ? { ...c, port: draftPort.value || undefined } : c))

function at(key: string) {
	return pointer(pointer(props.path, props.index), key)
}

const started = computed(() => ctx.value.strict || item.value.port !== undefined || item.value.value !== undefined || branch.value !== '')
const problems = computed(() => started.value ? caseProblems(draftCases.value, props.index, props.type, props.caseSensitive, ctx.value.choices) : [])
const portError = computed(() => ctx.value.issues.find(x => x.path === at('port') && x.severity === 'error')?.message)

function problemText(key: 'port' | 'value') {
	const found = problems.value.find(p => p.key === key)
	if (!found) return undefined
	if (ctx.value.issues.some(i => i.path === at(key) || i.path?.startsWith(`${at(key)}/`))) return undefined
	return t(`automations.switch.problems.${found.problem}`, { branch: draftPort.value, n: found.n ?? 0 })
}

const shared = computed(() => {
	const port = draftPort.value
	if (!port || reservedBranches.includes(port)) return undefined
	const first = props.cases.findIndex((c, i) => i < props.index && c.port === port)
	return first < 0 ? undefined : first + 1
})

const explanation = computed(() => {
	const port = draftPort.value
	const v = item.value.value
	if (!port || v === undefined || v === null || reservedBranches.includes(port)) return ''
	const match = literal(v, ctx.value.sourceLabel, inputType.value, ctx.value.choices)
	const on = valueText(ctx.value.settings.value, ctx.value.sourceLabel, ctx.value.choices)
	return on ? t('automations.switch.routes', { branch: port, value: on, match }) : t('automations.switch.routesAny', { branch: port, match })
})

function set(key: string, value: unknown) {
	const next = { ...item.value }
	if (value === undefined) delete next[key]
	else next[key] = value
	emit('update', next)
	ctx.value.touch(at(key))
}

function commit() {
	const port = finishBranch(branch.value)
	branch.value = port
	const was = item.value.port ?? ''
	if (port === was) return
	if (port && was && !reservedBranches.includes(port)) {
		const stillUsed = props.cases.some((c, i) => i !== props.index && c.port === was)
		ctx.value.renameBranch?.(was, port, stillUsed)
	}
	set('port', port || undefined)
}

let removed = false
function remove() {
	removed = true
	emit('remove')
}

onBeforeUnmount(() => {
	if (!removed && !ctx.value.readonly) commit()
})
</script>
