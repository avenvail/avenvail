<template>
	<UInput v-if="custom" :id="id" ref="textInput" v-model="model" :disabled="disabled" :size="size" :aria-describedby="describedby" class="w-full font-mono" @focus="typing = true" @blur="typing = false" />
	<div v-else ref="root" data-testid="date-or-time" @focusout="leave">
		<div class="flex flex-wrap items-center gap-2">
			<UInputDate :id="id" v-model="day" :disabled="disabled" :size="size" :aria-label="t('automations.values.date')" :aria-describedby="describedby" :ui="{ base: clearable && day ? 'pe-14' : undefined, trailing: 'gap-0.5' }" class="min-w-40 flex-1">
				<template #trailing>
					<AppIconButton v-if="clearable && day" icon="i-lucide-x" :label="t('automations.values.clearDate')" variant="link" size="sm" class="px-0" :disabled="disabled" @click="day = undefined" />
					<UPopover v-model:open="calendarOpen">
						<AppIconButton icon="i-lucide-calendar" :label="t('automations.values.pickDate')" variant="link" size="sm" class="px-0" :disabled="disabled" />
						<template #content>
							<UCalendar v-model="day" class="p-2" @update:model-value="calendarOpen = false" />
						</template>
					</UPopover>
				</template>
			</UInputDate>
			<AutomationsFieldsTimeOfDay
				v-if="!dateOnly"
				:id="id && `${id}-time`"
				:key="timeKey"
				ref="timeInput"
				v-model="time"
				:disabled="disabled || !day"
				:clearable="!timeRequired"
				:size="size"
				:describedby="timeDescribedby"
				:invalid="showIncomplete"
				class="shrink-0"
				@incomplete="timeIncomplete = $event"
			/>
		</div>
		<p v-if="showIncomplete" :id="incompleteId" class="mt-2 text-sm text-error" data-testid="date-incomplete">
			{{ t('automations.values.completeTime') }}
		</p>
	</div>
</template>

<script setup lang="ts">
import type { CalendarDate, Time } from '@internationalized/date'

const props = defineProps<{
	id?: string
	disabled?: boolean
	size?: 'sm' | 'md'
	clearable?: boolean
	describedby?: string
	/** For an exact moment: a date waits for its time instead of meaning the whole day, and the time can't be cleared. */
	timeRequired?: boolean
	/** Only a calendar day, with no time input. */
	dateOnly?: boolean
}>()
const model = defineModel<string | undefined>()
const { t } = useI18n()
const calendarOpen = ref(false)

const parsed = computed(() => parseDateOrTime(model.value))
const typing = ref(false)
const custom = computed(() => typing.value || (!!model.value && !parsed.value))

const pending = ref<CalendarDate>()
const timeIncomplete = ref(false)
const timeKey = ref(0)
watch(model, (value) => {
	pending.value = undefined
	if (!value && timeIncomplete.value) letGoOfTime()
})

/** Drops a time typed in part, and redraws its input, which otherwise keeps the typed digits. */
function letGoOfTime() {
	timeIncomplete.value = false
	timeKey.value++
}
const unfinished = computed(() => !!pending.value || timeIncomplete.value)

const root = useTemplateRef<HTMLElement>('root')
const timeInput = useTemplateRef<{ focus: () => void }>('timeInput')
const left = ref(false)
const showIncomplete = computed(() => left.value && unfinished.value)
const incompleteId = useId()
const timeDescribedby = computed(() => [props.describedby, showIncomplete.value ? incompleteId : undefined].filter(Boolean).join(' ') || undefined)
watch(unfinished, (v) => { if (!v) left.value = false })

function leave(event: FocusEvent) {
	const next = event.relatedTarget as Node | null
	if (calendarOpen.value || (next && root.value?.contains(next))) return
	left.value = true
}

const textInput = useTemplateRef<{ inputRef?: HTMLInputElement | null }>('textInput')
defineExpose({
	/** Moves focus to the time, or to the text of a value the pickers can't show. */
	focus: () => {
		if (custom.value) textInput.value?.inputRef?.focus()
		else if (props.dateOnly) root.value?.querySelector<HTMLElement>('[role="spinbutton"]')?.focus()
		else timeInput.value?.focus()
	},
})

/** Shows that the date still needs a time and moves focus to it. */
function reveal() {
	left.value = true
	timeInput.value?.focus()
}

const incomplete = inject(incompleteInputsKey, null)
const key = Symbol('date-or-time')
watch(unfinished, (v) => {
	if (v) incomplete?.set(key, reveal)
	else incomplete?.delete(key)
})
onBeforeUnmount(() => incomplete?.delete(key))

const day = computed({
	get: () => parsed.value?.date ?? pending.value,
	set: (v: CalendarDate | null | undefined) => {
		if (!v) {
			pending.value = undefined
			if (timeIncomplete.value) letGoOfTime()
			model.value = undefined
			return
		}
		const time = parsed.value?.time
		if (v && props.timeRequired && !time) {
			pending.value = v
			return
		}
		pending.value = undefined
		model.value = writeDateOrTime(v, time)
	},
})

const time = computed({
	get: () => parsed.value?.time,
	set: (v: Time | null | undefined) => {
		const date = parsed.value?.date ?? pending.value
		if (!date || (props.timeRequired && !v)) return
		model.value = writeDateOrTime(date, v ?? undefined)
	},
})
</script>
