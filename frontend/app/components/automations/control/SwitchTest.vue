<template>
	<section v-if="testStep" class="space-y-3" data-testid="switch-test">
		<h4 class="text-sm font-semibold text-highlighted">
			{{ t('automations.switch.test.title') }}
		</h4>
		<p v-if="!latest || testStep.state === 'skipped'" class="text-sm text-muted">
			{{ t('automations.switch.test.notRun') }}
		</p>
		<template v-else>
			<p v-if="latest.state === 'failed'" class="flex items-start gap-1.5 text-sm text-error" data-testid="switch-test-error">
				<UIcon name="i-lucide-circle-alert" class="size-4 shrink-0 mt-0.5" />
				{{ t('automations.switch.test.failed') }}
			</p>
			<p v-else-if="!recorded" class="text-sm text-muted" data-testid="switch-test-no-details">
				{{ t('automations.switch.test.noDetails') }}
			</p>
			<template v-else>
				<p v-if="stale" class="text-sm text-warning flex items-start gap-1.5">
					<UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0 mt-0.5" />
					{{ t('automations.switch.test.stale') }}
				</p>
				<dl class="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1 text-sm">
					<dt class="text-muted">
						{{ t('automations.switch.test.evaluated') }}
					</dt>
					<dd class="text-default break-words" data-testid="switch-evaluated">
						{{ evaluated }}
					</dd>
					<dt class="text-muted">
						{{ t('automations.switch.test.type') }}
					</dt>
					<dd class="text-default" data-testid="switch-evaluated-type">
						{{ t(`automations.values.types.${evaluatedType}`) }}
					</dd>
				</dl>
				<ol class="space-y-2">
					<li v-for="row in rows" :key="row.n" class="rounded-lg border border-default p-3 flex items-start gap-3" :data-testid="`case-result-${row.n - 1}`">
						<div class="flex-1 min-w-0">
							<p class="text-xs text-muted">
								{{ t('automations.switch.numbered', { n: row.n }) }}
							</p>
							<p class="text-sm font-medium text-highlighted break-words">
								{{ row.text }}
							</p>
						</div>
						<p class="flex items-center gap-1.5 text-sm shrink-0" :class="row.tone" data-testid="case-outcome">
							<UIcon :name="row.icon" class="size-4 shrink-0" />
							{{ row.outcome }}
						</p>
					</li>
				</ol>
				<p v-if="fallback" class="text-sm text-muted flex items-start gap-1.5" data-testid="switch-fallback-used">
					<UIcon name="i-lucide-corner-down-right" class="size-4 shrink-0 mt-0.5" />
					{{ t('automations.switch.test.fallbackUsed') }}
				</p>
			</template>
			<dl v-if="latest.port" class="grid grid-cols-[max-content_minmax(0,1fr)] gap-x-4 gap-y-1 text-sm">
				<dt class="text-muted">
					{{ t('automations.switch.test.selected') }}
				</dt>
				<dd class="font-medium text-highlighted" data-testid="switch-test-branch">
					{{ portName(t, latest.port) }}
				</dd>
			</dl>
		</template>
	</section>
</template>

<script setup lang="ts">
const props = defineProps<{ step: StepDefinition, testStep?: StepItem, testHistory: HistoryItem[], choices: ValueChoice[], sourceLabel: (source: string) => string }>()
const { t } = useI18n()
const { literal } = useStepSummary()
const display = useTestValue()

const latest = computed(() => props.testHistory.at(-1))
const draft = computed(() => (Array.isArray(props.step.settings.cases) ? props.step.settings.cases : []) as SwitchCase[])
const resolved = computed(() => (latest.value?.settings ?? {}) as { value?: unknown, cases?: SwitchCase[], caseSensitive?: boolean })
const ran = computed(() => Array.isArray(resolved.value.cases) ? resolved.value.cases : draft.value)
const outputs = computed(() => (latest.value?.outputs ?? {}) as { case?: string, caseNumber?: number | null })
const recorded = computed(() => 'caseNumber' in outputs.value)
const matched = computed(() => typeof outputs.value.caseNumber === 'number' ? outputs.value.caseNumber : undefined)
const fallback = computed(() => latest.value?.state === 'succeeded' && recorded.value && matched.value === undefined)
const draftValue = computed(() => props.step.settings.value)

const stale = computed(() => {
	const sameCases = JSON.stringify(ran.value.map(c => [c.port, c.value])) === JSON.stringify(draft.value.map(c => [c.port, c.value]))
	const sameValue = isRefBinding(draftValue.value) || isTemplate(draftValue.value) || JSON.stringify(draftValue.value ?? null) === JSON.stringify(resolved.value.value ?? null)
	return !sameCases || !sameValue || !!props.step.settings.caseSensitive !== !!resolved.value.caseSensitive
})

const evaluated = computed(() => display(resolved.value.value))
const evaluatedType = computed<ValueType>(() => {
	const declared = conditionValueType(draftValue.value, props.choices)
	if (declared !== 'any' && declared !== 'string') return declared
	const v = resolved.value.value
	if (typeof v === 'number') return 'number'
	if (typeof v === 'boolean') return 'boolean'
	if (Array.isArray(v)) return 'list'
	return declared === 'string' || typeof v === 'string' ? 'string' : 'any'
})

const rows = computed(() => {
	const type = caseInputType(conditionValueType(draftValue.value, props.choices))
	return ran.value.map((c, i) => {
		const n = i + 1
		const state = matched.value === undefined ? 'notMatched' : n < matched.value ? 'notMatched' : n === matched.value ? 'matched' : 'notEvaluated'
		const match = c.value === undefined || c.value === null ? t('automations.switch.test.noValue') : literal(c.value, props.sourceLabel, type, props.choices)
		return {
			n,
			text: t('automations.switch.routesAny', { branch: c.port || t('automations.switch.test.noBranch'), match }),
			outcome: t(`automations.switch.test.${state}`),
			icon: state === 'matched' ? 'i-lucide-circle-check' : state === 'notMatched' ? 'i-lucide-circle-x' : 'i-lucide-circle-dashed',
			tone: state === 'matched' ? 'text-success' : state === 'notMatched' ? 'text-muted' : 'text-dimmed',
		}
	})
})
</script>
