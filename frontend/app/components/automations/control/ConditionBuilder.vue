<template>
	<div class="space-y-4" :data-testid="`setting-${path}`">
		<UFormField
			v-if="matchSchema && rows.length > 1"
			:label="t('automations.conditions.match')"
			:help="match === 'any' ? t('automations.conditions.matchAnyHelp') : t('automations.conditions.matchAllHelp')"
			size="sm"
			data-testid="setting-/match"
		>
			<USelect :model-value="match ?? 'all'" :items="matchItems" :disabled="ctx.readonly" class="w-full max-w-64" data-testid="rules-match" @update:model-value="match = $event === 'all' ? undefined : String($event)" />
		</UFormField>

		<div v-if="!rows.length" class="rounded-lg border border-dashed border-default p-4 space-y-3" data-testid="conditions-empty">
			<p class="text-sm text-muted">
				{{ t('automations.conditions.empty') }}
			</p>
			<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.conditions.add')" :disabled="ctx.readonly" data-testid="add-row" @click="add" />
		</div>

		<div v-else class="space-y-2">
			<template v-for="(rule, i) in rows" :key="keys[i]">
				<USeparator v-if="i > 0" :label="glue" :ui="{ label: 'text-xs font-medium text-muted tracking-wide' }" data-testid="condition-separator" />
				<AutomationsControlConditionCard
					:rule="rule"
					:index="i"
					:path="path"
					:names="names"
					:item-schema="itemSchema"
					@update="update(i, $event)"
					@remove="remove(i)"
				/>
			</template>
		</div>

		<UButton v-if="rows.length" icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.conditions.add')" :disabled="ctx.readonly || rows.length >= (schema.maxItems ?? 20)" data-testid="add-row" @click="add" />

		<div class="border-t border-default pt-4">
			<AutomationsControlBranches :title="t('automations.conditions.branches.title')" :branches="branches" :notice="notice" testid="branch-behavior" />
		</div>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'
import type { BranchLine } from './Branches.vue'

const props = defineProps<{ schema: SettingSchema, matchSchema?: SettingSchema, path: string, names: string[] }>()
const rules = defineModel<ConditionRule[] | undefined>('rules')
const match = defineModel<string | undefined>('match')
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t } = useI18n()
const { condition } = useStepSummary()

const itemSchema = computed(() => props.schema.items as ObjectSchema)
const rows = computed(() => rules.value ?? [])
const glue = computed(() => match.value === 'any' ? t('automations.conditions.or') : t('automations.conditions.and'))

let nextKey = 0
const keys = ref<number[]>([])
watch(() => rows.value.length, (n) => {
	while (keys.value.length < n) keys.value.push(nextKey++)
	keys.value.length = n
}, { immediate: true })

const matchItems = computed(() => [
	{ label: t('automations.conditions.matchAll'), value: 'all' },
	{ label: t('automations.conditions.matchAny'), value: 'any' },
])

function complete(rule: ConditionRule) {
	const type = conditionValueType(rule.value, ctx.value.choices)
	return !!shownOperator(rule) && !conditionProblems(rule, type, ctx.value.choices).length
}

const notice = computed(() => {
	if (!rows.value.length) return t('automations.conditions.branches.none')
	return rows.value.every(complete) ? undefined : t('automations.conditions.branches.incomplete')
})

const branches = computed<BranchLine[]>(() => {
	const n = rows.value.length
	const any = match.value === 'any'
	const only = n === 1 ? condition(rows.value[0]!, ctx.value.sourceLabel, conditionValueType(rows.value[0]!.value, ctx.value.choices), ctx.value.choices) : ''
	const name = (port: string) => t('automations.conditions.branches.branch', { name: portName(t, port) })
	return [
		{
			port: 'true',
			icon: 'i-lucide-check',
			label: name('true'),
			text: n === 1 ? t('automations.conditions.branches.trueOne', { condition: only }) : t(any ? 'automations.conditions.branches.trueAny' : 'automations.conditions.branches.trueAll', { n }),
		},
		{
			port: 'false',
			icon: 'i-lucide-x',
			label: name('false'),
			text: n === 1 ? t('automations.conditions.branches.falseOne') : t(any ? 'automations.conditions.branches.falseAny' : 'automations.conditions.branches.falseAll'),
		},
	]
})

function update(index: number, rule: ConditionRule) {
	rules.value = rows.value.map((r, i) => i === index ? rule : r)
}

function add() {
	rules.value = [...rows.value, {}]
}

function remove(index: number) {
	keys.value.splice(index, 1)
	rules.value = rows.value.filter((_, i) => i !== index)
}
</script>
