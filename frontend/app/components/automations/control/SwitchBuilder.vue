<template>
	<div class="space-y-6" :data-testid="`setting-${path}`">
		<section class="space-y-3" data-testid="switch-value">
			<div class="space-y-1">
				<h3 class="text-sm font-semibold text-highlighted">
					{{ t('automations.switch.valueTitle') }}
				</h3>
				<p class="text-sm text-muted max-w-prose">
					{{ t('automations.switch.valueHelp') }}
				</p>
			</div>
			<div>
				<AutomationsSettingField
					:model-value="value"
					:schema="valueSchema"
					name="value"
					:names="['value']"
					path="/value"
					:label="t('automations.switch.valueTitle')"
					hide-label
					prefer-reference
					labeled
					@update:model-value="setValue"
				/>
				<AutomationsControlProblem :text="valueProblem" />
			</div>
		</section>

		<section class="space-y-3 border-t border-default pt-6" data-testid="switch-cases">
			<div class="space-y-1">
				<h3 class="text-sm font-semibold text-highlighted">
					{{ t('automations.switch.casesTitle') }}
				</h3>
				<p class="text-sm text-muted max-w-prose">
					{{ t('automations.switch.casesHelp') }}
				</p>
			</div>

			<div v-if="!rows.length" class="rounded-lg border border-dashed border-default p-4 space-y-3" data-testid="cases-empty">
				<p class="text-sm text-muted">
					{{ t('automations.switch.empty') }}
				</p>
				<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.switch.add')" :disabled="ctx.readonly" data-testid="add-case" @click="add" />
			</div>

			<template v-else>
				<div class="space-y-2">
					<AutomationsControlSwitchCase
						v-for="(_, i) in rows"
						:key="keys[i]"
						:cases="rows"
						:index="i"
						:path="path"
						:names="names"
						:item-schema="itemSchema"
						:type="type"
						:case-sensitive="caseSensitive"
						@update="update(i, $event)"
						@remove="remove(i)"
					/>
				</div>
				<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.switch.add')" :disabled="ctx.readonly || rows.length >= (schema.maxItems ?? 20)" data-testid="add-case" @click="add" />
			</template>
		</section>

		<section class="space-y-2 border-t border-default pt-6" data-testid="switch-fallback">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.switch.fallbackTitle') }}
			</h3>
			<p class="text-sm">
				<span class="font-medium text-highlighted">{{ portName(t, 'default') }}</span>
				<span class="text-muted"> · {{ t('automations.switch.fallback') }}</span>
			</p>
			<p class="text-sm text-muted">
				{{ t('automations.switch.firstMatch') }}
			</p>
		</section>

		<div class="border-t border-default pt-4">
			<AutomationsControlBranches :title="t('automations.switch.previewTitle')" :branches="branches" :notice="notice" testid="branch-preview" />
		</div>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'
import type { BranchLine } from './Branches.vue'

const props = defineProps<{ schema: SettingSchema, valueSchema: SettingSchema, path: string, names: string[] }>()
const cases = defineModel<SwitchCase[] | undefined>('cases')
const value = defineModel<unknown>('value')
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t } = useI18n()
const { literal } = useStepSummary()

const itemSchema = computed(() => props.schema.items as ObjectSchema)
const rows = computed(() => cases.value ?? [])
const type = computed(() => conditionValueType(value.value, ctx.value.choices))
const caseSensitive = computed(() => ctx.value.settings.caseSensitive === true)

let nextKey = 0
const keys = ref<number[]>([])
watch(() => rows.value.length, (n) => {
	while (keys.value.length < n) keys.value.push(nextKey++)
	keys.value.length = n
}, { immediate: true })

const valueProblem = computed(() => {
	if (ctx.value.issues.some(i => i.path === '/value')) return undefined
	if (value.value === undefined) return ctx.value.strict ? t('automations.switch.problems.evaluate-missing') : undefined
	return isRefBinding(value.value) && !findChoice(ctx.value.choices, value.value.ref) ? t('automations.conditions.problems.value-unavailable') : undefined
})

const complete = computed(() => rows.value.every((_, i) => !caseProblems(rows.value, i, type.value, caseSensitive.value, ctx.value.choices).some(p => p.problem !== 'value-unreachable')))

const notice = computed(() => rows.value.length && !complete.value ? t('automations.switch.previewIncomplete') : undefined)

const branches = computed<BranchLine[]>(() => {
	const input = caseInputType(type.value)
	const list: BranchLine[] = switchBranches(rows.value).map(({ port, indexes }) => {
		const values = indexes
			.filter(i => shadowedBy(rows.value, i, caseSensitive.value) === undefined)
			.map(i => literal(rows.value[i]!.value, ctx.value.sourceLabel, input, ctx.value.choices))
		if (!values.length) return { port, invalid: true, icon: 'i-lucide-triangle-alert', text: t('automations.switch.previewNever') }
		return { port, text: t('automations.switch.previewWhen', { values: values.join(` ${t('automations.switch.or')} `) }) }
	})
	list.push({ port: 'default', icon: 'i-lucide-corner-down-right', text: t('automations.switch.fallback') })
	return list
})

function setValue(next: unknown) {
	value.value = next
}

function update(index: number, item: SwitchCase) {
	cases.value = rows.value.map((c, i) => i === index ? item : c)
}

function add() {
	cases.value = [...rows.value, {}]
}

function remove(index: number) {
	keys.value.splice(index, 1)
	cases.value = rows.value.filter((_, i) => i !== index)
}
</script>
