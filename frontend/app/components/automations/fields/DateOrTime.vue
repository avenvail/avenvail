<template>
	<UInput v-if="custom" :id="id" v-model="model" :disabled="disabled" :size="size" class="w-full font-mono" />
	<div v-else class="flex flex-wrap items-center gap-2" data-testid="date-or-time">
		<UInputDate :id="id" v-model="day" :disabled="disabled" :size="size" :aria-label="t('automations.values.date')" class="min-w-40 flex-1">
			<template #trailing>
				<UPopover v-model:open="calendarOpen">
					<AppIconButton icon="i-lucide-calendar" :label="t('automations.values.pickDate')" variant="link" size="sm" class="px-0" :disabled="disabled" />
					<template #content>
						<UCalendar v-model="day" class="p-2" @update:model-value="calendarOpen = false" />
					</template>
				</UPopover>
			</template>
		</UInputDate>
		<UInputTime v-model="time" :disabled="disabled || !day" :size="size" :aria-label="t('automations.values.time')" class="w-32">
			<template v-if="time" #trailing>
				<AppIconButton icon="i-lucide-x" :label="t('automations.values.clearTime')" variant="link" size="sm" class="px-0" :disabled="disabled" @click="time = undefined" />
			</template>
		</UInputTime>
	</div>
</template>

<script setup lang="ts">
import type { CalendarDate, Time } from '@internationalized/date'

defineProps<{ id?: string, disabled?: boolean, size?: 'sm' | 'md' }>()
const model = defineModel<string | undefined>()
const { t } = useI18n()
const calendarOpen = ref(false)

const parsed = computed(() => parseDateOrTime(model.value))
const custom = computed(() => !!model.value && !parsed.value)

const day = computed({
	get: () => parsed.value?.date,
	set: (v: CalendarDate | null | undefined) => { model.value = v ? writeDateOrTime(v, parsed.value?.time) : undefined },
})

const time = computed({
	get: () => parsed.value?.time,
	set: (v: Time | null | undefined) => {
		if (parsed.value) model.value = writeDateOrTime(parsed.value.date, v ?? undefined)
	},
})
</script>
