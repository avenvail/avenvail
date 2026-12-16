<template>
	<UInput
		v-if="raw"
		:id="id"
		v-model="model"
		:disabled="disabled"
		:size="size"
		:placeholder="placeholder ?? 'steps.step.output'"
		class="w-full"
		:ui="{ base: 'font-mono text-xs' }"
		:aria-describedby="describedby"
		data-testid="value-ref-raw"
	/>
	<div v-else class="flex items-center gap-1">
		<UPopover v-model:open="open" :content="{ align: 'start' }">
			<UButton
				:id="id"
				color="neutral"
				variant="outline"
				:size="size"
				:icon="icon"
				:label="model ? label : (placeholder ?? t('automations.values.choose'))"
				:title="model && detailed ? model : undefined"
				:disabled="disabled"
				class="flex-1 min-w-0 w-full justify-start font-normal"
				:class="{ 'text-dimmed': !model }"
				:ui="{ label: 'truncate', leadingIcon: choice?.mayBeMissing || (model && !choice) ? 'text-warning' : 'text-muted' }"
				:aria-describedby="describedby"
				data-testid="value-ref"
			>
				<template v-if="detailed && model && choice" #trailing>
					<span class="ms-auto text-meta text-dimmed shrink-0" data-testid="value-ref-type">{{ t(`automations.values.types.${choice.type}`) }}</span>
				</template>
			</UButton>
			<template #content>
				<AutomationsValueTree :choices="choices" :want="want" :accepts="accepts" :source-label="sourceLabel" @pick="pick" />
			</template>
		</UPopover>
		<AppIconButton v-if="detailed && model && !disabled" icon="i-lucide-x" :size="size ?? 'md'" :label="t('automations.values.clear')" class="shrink-0 text-muted" data-testid="value-ref-clear" @click="model = ''" />
	</div>
	<p v-if="model && choice?.mayBeMissing" class="mt-1 text-meta text-warning">
		{{ t('automations.values.mayBeMissingHelp') }}
	</p>
</template>

<script setup lang="ts">
const props = defineProps<{
	want: ValueType
	/** Formats the setting reads, from its schema's x-accepts. Values of other declared formats aren't offered. */
	accepts?: string[]
	choices: ValueChoice[]
	sourceLabel: (source: string) => string
	sourceIcon?: (source: string) => string | undefined
	id?: string
	raw?: boolean
	disabled?: boolean
	placeholder?: string
	size?: 'sm' | 'md'
	describedby?: string
	/** Shows the value's type and its path on hover, for pickers where the type decides what comes next. */
	detailed?: boolean
}>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()
const { refLabel } = useStepSummary()
const open = ref(false)

const choice = computed(() => model.value ? findChoice(props.choices, model.value) : undefined)
const label = computed(() => model.value ? refLabel(model.value, props.sourceLabel, props.choices) : '')
const icon = computed(() => {
	if (!model.value) return 'i-lucide-braces'
	if (choice.value?.mayBeMissing) return 'i-lucide-triangle-alert'
	if (!choice.value) return 'i-lucide-circle-help'
	const source = choice.value.source
	if (source === 'subject') return 'i-lucide-file'
	if (source === 'run') return 'i-lucide-play'
	if (source === 'owner') return 'i-lucide-user'
	return props.sourceIcon?.(source) || 'i-lucide-braces'
})

function pick(path: string) {
	model.value = path
	open.value = false
}

defineExpose({ open: () => { open.value = true } })
</script>
