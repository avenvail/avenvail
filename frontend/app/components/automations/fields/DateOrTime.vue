<template>
	<UInput v-if="custom" :id="id" v-model="model" :disabled="disabled" :size="size" :aria-describedby="describedby" class="w-full font-mono" @focus="typing = true" @blur="typing = false" />
	<div v-else class="flex flex-wrap items-center gap-2" data-testid="date-or-time">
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
		<AutomationsFieldsTimeOfDay :id="id && `${id}-time`" v-model="time" :disabled="disabled || !day" :clearable="!timeRequired" :size="size" :describedby="describedby" class="shrink-0" />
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
}>()
const model = defineModel<string | undefined>()
const { t } = useI18n()
const calendarOpen = ref(false)

const parsed = computed(() => parseDateOrTime(model.value))
const typing = ref(false)
const custom = computed(() => typing.value || (!!model.value && !parsed.value))

const pending = ref<CalendarDate>()
watch(model, () => { pending.value = undefined })

const day = computed({
	get: () => parsed.value?.date ?? pending.value,
	set: (v: CalendarDate | null | undefined) => {
		const time = parsed.value?.time
		if (v && props.timeRequired && !time) {
			pending.value = v
			return
		}
		pending.value = undefined
		model.value = v ? writeDateOrTime(v, time) : undefined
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
