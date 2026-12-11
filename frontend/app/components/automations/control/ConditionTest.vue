<template>
	<section v-if="testStep" class="space-y-3" data-testid="condition-test">
		<h4 class="text-sm font-semibold text-highlighted">
			{{ t('automations.conditions.test.title') }}
		</h4>
		<p v-if="!latest || testStep.state === 'skipped'" class="text-sm text-muted">
			{{ t('automations.conditions.test.notRun') }}
		</p>
		<template v-else>
			<p v-if="latest.state === 'failed'" class="flex items-start gap-1.5 text-sm text-error" data-testid="condition-test-error">
				<UIcon name="i-lucide-circle-alert" class="size-4 shrink-0 mt-0.5" />
				{{ t('automations.conditions.test.failed') }}
			</p>
			<p v-else-if="!results" class="text-sm text-muted">
				{{ t('automations.conditions.test.noDetails') }}
			</p>
			<template v-else>
				<p v-if="stale" class="text-sm text-warning flex items-start gap-1.5">
					<UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0 mt-0.5" />
					{{ t('automations.conditions.test.stale') }}
				</p>
				<ol class="space-y-2">
					<li v-for="(row, i) in rows" :key="i" class="rounded-lg border border-default p-3 space-y-2" :data-testid="`condition-result-${i}`">
						<div>
							<p class="text-xs text-muted">
								{{ t('automations.conditions.numbered', { n: i + 1 }) }}
							</p>
							<p class="text-sm font-medium text-highlighted break-words">
								{{ row.text }}
							</p>
						</div>
						<dl class="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1 text-sm">
							<dt class="text-muted">
								{{ t('automations.conditions.test.actual') }}
							</dt>
							<dd class="text-default break-words" data-testid="condition-actual">
								{{ row.actual }}
							</dd>
							<template v-if="row.expected !== undefined">
								<dt class="text-muted">
									{{ t('automations.conditions.test.expected') }}
								</dt>
								<dd class="text-default break-words" data-testid="condition-expected">
									{{ row.expected }}
								</dd>
							</template>
							<dt class="text-muted">
								{{ t('automations.conditions.test.result') }}
							</dt>
							<dd class="flex items-start gap-1.5" :class="row.tone" data-testid="condition-outcome">
								<UIcon :name="row.icon" class="size-4 shrink-0 mt-0.5" />
								{{ row.outcome }}
							</dd>
						</dl>
					</li>
				</ol>
			</template>
			<dl class="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1 text-sm">
				<template v-if="rows.length > 1">
					<dt class="text-muted">
						{{ t('automations.conditions.test.matchMode') }}
					</dt>
					<dd class="text-default">
						{{ ranMatch === 'any' ? t('automations.conditions.matchAny') : t('automations.conditions.matchAll') }}
					</dd>
				</template>
				<template v-if="latest.port">
					<dt class="text-muted">
						{{ t('automations.conditions.test.selected') }}
					</dt>
					<dd class="font-medium text-highlighted" data-testid="condition-test-branch">
						{{ portName(t, latest.port) }}
					</dd>
				</template>
			</dl>
		</template>
	</section>
</template>

<script setup lang="ts">
const props = defineProps<{ step: StepDefinition, testStep?: StepItem, testHistory: HistoryItem[], choices: ValueChoice[], sourceLabel: (source: string) => string }>()
const { t } = useI18n()
const { condition } = useStepSummary()
const display = useTestValue()

const latest = computed(() => props.testHistory.at(-1))
const draft = computed(() => (Array.isArray(props.step.settings.rules) ? props.step.settings.rules : []) as ConditionRule[])
const outputs = computed(() => (latest.value?.outputs ?? {}) as { conditions?: { met: boolean, reason?: string }[] })
const results = computed(() => Array.isArray(outputs.value.conditions) ? outputs.value.conditions : null)
const ranSettings = computed(() => (latest.value?.settings ?? {}) as { rules?: ConditionRule[], match?: string })
const resolved = computed(() => ranSettings.value.rules ?? [])
const ranMatch = computed(() => ranSettings.value.match ?? 'all')

/** Whether a setting the test resolved still matches the draft. Values from the run can't be compared, only fixed ones. */
function same(draftValue: unknown, ranValue: unknown) {
	if (isRefBinding(draftValue) || isTemplate(draftValue)) return true
	return JSON.stringify(draftValue ?? null) === JSON.stringify(ranValue ?? null)
}

function unchanged(rule: ConditionRule | undefined, ran: ConditionRule | undefined) {
	if (!rule || !ran) return false
	return rule.operator === ran.operator && !!rule.caseSensitive === !!ran.caseSensitive && same(rule.value, ran.value) && same(rule.operand, ran.operand)
}

const stale = computed(() => !!results.value && (
	results.value.length !== draft.value.length
	|| (props.step.settings.match ?? 'all') !== ranMatch.value
	|| results.value.some((_, i) => !unchanged(draft.value[i], resolved.value[i]))))

const rows = computed(() => (results.value ?? []).map((result, i) => {
	const ran = resolved.value[i]
	const rule = !stale.value ? draft.value[i] ?? {} : ran ?? {}
	const operator = shownOperator(ran ?? rule)
	const text = condition(rule, props.sourceLabel, conditionValueType(rule.value, props.choices), props.choices) || t('automations.conditions.numbered', { n: i + 1 })
	const reason = result.reason && !result.met ? t(`automations.conditions.test.reasons.${result.reason}`) : undefined
	return {
		text,
		actual: ran ? display('value' in ran ? ran.value : undefined) : t('automations.conditions.test.missing'),
		expected: ran && needsOperand(operator) ? display('operand' in ran ? ran.operand : undefined) : undefined,
		outcome: result.met ? t('automations.conditions.test.met') : reason ?? t('automations.conditions.test.notMet'),
		icon: result.met ? 'i-lucide-circle-check' : reason ? 'i-lucide-triangle-alert' : 'i-lucide-circle-x',
		tone: result.met ? 'text-success' : reason ? 'text-warning' : 'text-muted',
	}
}))
</script>
