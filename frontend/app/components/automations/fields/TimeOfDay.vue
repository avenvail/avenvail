<template>
	<div ref="root" class="w-32" @keydown="check">
		<UInputTime
			:id="id"
			:key="resetKey"
			:model-value="model"
			:disabled="disabled"
			:size="size"
			:color="invalid ? 'error' : undefined"
			:highlight="invalid"
			:aria-invalid="invalid || undefined"
			:aria-label="t('automations.values.time')"
			:aria-describedby="describedby"
			class="w-full"
			@update:model-value="input"
		>
			<template v-if="model && clearable" #trailing>
				<AppIconButton icon="i-lucide-x" :label="t('automations.values.clearTime')" variant="link" size="sm" class="px-0" :disabled="disabled" @click="clear(true)" />
			</template>
		</UInputTime>
	</div>
</template>

<script setup lang="ts">
import type { Time } from '@internationalized/date'
import { formFieldInjectionKey } from '@nuxt/ui/composables/useFormField'

/** The time half of DateOrTime, kept out of the form field so its id doesn't replace the date's as the label's target. */
const { clearable = true } = defineProps<{ id?: string, disabled?: boolean, size?: 'sm' | 'md', describedby?: string, clearable?: boolean, invalid?: boolean }>()
const model = defineModel<Time | undefined>()
const emit = defineEmits<{ incomplete: [boolean] }>()
const { t } = useI18n()
provide(formFieldInjectionKey, undefined)

const root = useTemplateRef<HTMLElement>('root')
const units = ['hour', 'minute', 'second']

function input(value: unknown) {
	if (value) {
		emit('incomplete', false)
		model.value = value as Time
		return
	}
	void check()
}

/** Reads the segments after each edit: a time cleared only in part, or a required one cleared, is reported as incomplete rather than saved. */
async function check() {
	await nextTick()
	const segments = [...root.value?.querySelectorAll<HTMLElement>('[data-reka-time-field-segment]') ?? []]
		.filter(s => units.includes(s.dataset.rekaTimeFieldSegment ?? ''))
	const empty = segments.filter(s => s.hasAttribute('data-placeholder')).length
	if (!segments.length || empty === 0) return
	if (empty === segments.length && clearable) clear(false)
	else emit('incomplete', true)
}

watch(model, (value) => {
	if (value) emit('incomplete', false)
})

const resetKey = ref(0)

/** Clears the time; a button clear also redraws the input, which keeps a segment that was emptied by hand otherwise. */
function clear(redraw: boolean) {
	emit('incomplete', false)
	if (redraw) resetKey.value++
	if (model.value) model.value = undefined
}

defineExpose({
	focus: () => root.value?.querySelector<HTMLElement>('[role="spinbutton"]')?.focus(),
})
</script>
