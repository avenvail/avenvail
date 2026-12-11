<template>
	<div class="@container rounded-lg border border-default p-3 space-y-3" :data-testid="`row-${path}-${index}`">
		<div class="flex items-start gap-2">
			<p class="flex-1 min-w-0 text-sm font-medium text-highlighted break-words" data-testid="rule-label">
				{{ heading }}
			</p>
			<AppIconButton icon="i-lucide-trash-2" size="xs" class="-me-1 -mt-0.5 text-muted" :label="t('automations.conditions.remove', { n: index + 1 })" :disabled="ctx.readonly" data-testid="rule-remove" @click="emit('remove')" />
		</div>
		<div>
			<AutomationsSettingField
				:model-value="rule.value"
				:schema="valueSchema"
				name="value"
				:names="[...names, 'value']"
				:path="at('value')"
				:label="t('automations.conditions.value')"
				prefer-reference
				labeled
				compact
				@update:model-value="set('value', $event)"
			/>
			<AutomationsControlProblem :text="problemText('value')" />
		</div>
		<div class="grid gap-3" :class="{ '@md:grid-cols-2': operandShown }">
			<UFormField
				:label="t('automations.conditions.operator')"
				size="sm"
				:error="operatorError"
				:data-testid="`setting-${at('operator')}`"
				:data-issue="operatorError ? 'error' : problemText('operator') ? 'warning' : undefined"
			>
				<USelect
					:model-value="operator"
					:items="operatorItems"
					:placeholder="t('automations.conditions.chooseOperator')"
					:disabled="ctx.readonly"
					class="w-full"
					@update:model-value="setOperator($event as string)"
				/>
				<AutomationsControlProblem :text="problemText('operator')" />
			</UFormField>
			<div v-if="operandShown">
				<AutomationsSettingField
					:model-value="rule.operand"
					:schema="operandSchema"
					:value-type="operandType(type, operator)"
					name="operand"
					:names="[...names, 'operand']"
					:path="at('operand')"
					:label="t('automations.conditions.operand')"
					labeled
					compact
					@update:model-value="set('operand', $event)"
				/>
				<AutomationsControlProblem :text="problemText('operand')" />
			</div>
		</div>
		<USwitch
			v-if="matchCaseApplies(rule, type)"
			:model-value="rule.caseSensitive === true"
			:label="t('automations.conditions.caseSensitive')"
			size="sm"
			:disabled="ctx.readonly"
			data-testid="rule-case-sensitive"
			@update:model-value="set('caseSensitive', $event || undefined)"
		/>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ rule: ConditionRule, index: number, path: string, names: string[], itemSchema: ObjectSchema }>()
const emit = defineEmits<{ update: [rule: ConditionRule], remove: [] }>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t, te } = useI18n()
const { condition } = useStepSummary()

const valueSchema = computed(() => props.itemSchema.properties?.value ?? { 'x-type': 'any' as const })
const operandSchema = computed(() => props.itemSchema.properties?.operand ?? { 'x-type': 'any' as const })
const supported = computed(() => (props.itemSchema.properties?.operator?.enum ?? []) as string[])

const type = computed(() => conditionValueType(props.rule.value, ctx.value.choices))
const operator = computed(() => shownOperator(props.rule))
const operandShown = computed(() => needsOperand(operator.value))

const heading = computed(() => condition(props.rule, ctx.value.sourceLabel, type.value, ctx.value.choices) || t('automations.conditions.numbered', { n: props.index + 1 }))

function operatorLabel(op: string) {
	const date = `automations.conditions.dateOperators.${op}`
	return type.value === 'date-time' && te(date) ? t(date) : t(`automations.conditions.operators.${op}`)
}

const operatorItems = computed(() => operatorChoices(props.rule, type.value, supported.value).map(o => ({ label: operatorLabel(o), value: o })))

function at(key: string) {
	return pointer(pointer(props.path, props.index), key)
}

const operatorError = computed(() => ctx.value.issues.find(x => x.path === at('operator') && x.severity === 'error')?.message)

/** Problems show once the condition is started, or after a publish or test attempt, not on a new empty condition. */
const started = computed(() => ctx.value.strict || props.rule.operator !== undefined || props.rule.value !== undefined)
const problems = computed(() => started.value ? conditionProblems(props.rule, type.value, ctx.value.choices) : [])

function problemText(key: 'value' | 'operator' | 'operand') {
	const found = problems.value.find(p => p.key === key)
	if (!found) return undefined
	if (ctx.value.issues.some(i => i.path === at(key) || i.path?.startsWith(`${at(key)}/`))) return undefined
	return t(`automations.conditions.problems.${found.problem}`, { operator: operator.value ? operatorLabel(operator.value) : '', type: t(`automations.values.types.${type.value}`).toLowerCase() })
}

function set(key: string, value: unknown) {
	const next = { ...props.rule }
	if (value === undefined) delete next[key]
	else next[key] = value
	emit('update', withoutStaleMatchCase(next, conditionValueType(next.value, ctx.value.choices)))
	ctx.value.touch(at(key))
}

function setOperator(value: string) {
	emit('update', withoutStaleMatchCase(withOperator(props.rule, value), type.value))
	ctx.value.touch(at('operator'))
}
</script>
