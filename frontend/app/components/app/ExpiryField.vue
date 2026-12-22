<template>
	<UFormField :label="label" :name="name" :error="skipped ?? error">
		<USelect v-model="choice" :items="items" class="w-full" data-testid="expiry-select" />
		<div v-if="hours === customExpiry" class="mt-2 space-y-1">
			<UInput v-model="at" type="datetime-local" :min="min" class="w-full" :aria-label="t('expiry.atLabel')" data-testid="expiry-at" />
			<p class="text-meta text-muted" data-testid="expiry-zone">
				{{ t('expiry.timeZone', { zone }) }}
			</p>
		</div>
	</UFormField>
</template>

<script setup lang="ts">
const props = withDefaults(defineProps<{ label: string, presets: number[], name?: string, error?: string }>(), { name: 'expiry', error: undefined })
const hours = defineModel<number>('hours', { required: true })
const at = defineModel<string>('at', { required: true })

const { t, locale } = useI18n()

const presetLabels: Record<number, string> = { 0: 'never', 1: 'hour', 24: 'day', [24 * 7]: 'week', [24 * 30]: 'month' }

const items = computed(() => [
	...props.presets.map(h => ({ label: t(`fileDetail.expiry.${presetLabels[h]}`), value: String(h) })),
	{ label: t('expiry.custom'), value: String(customExpiry) },
])

const choice = computed({
	get: () => String(hours.value),
	set: (v: string) => {
		const value = Number(v)
		hours.value = value
		if (value === customExpiry && !at.value) at.value = localDateTimeInput(new Date(Date.now() + 7 * 24 * 3600_000).toISOString(), accountTimeZone())
	},
})

const openedAt = new Date().toISOString()
const min = computed(() => localDateTimeInput(openedAt, accountTimeZone()))
const zone = computed(() => {
	const timeZone = accountTimeZone()
	const instant = instantFromLocalInput(at.value, timeZone)
	return timeZoneName(timeZone, locale.value, instant ? new Date(instant) : new Date())
})
const skipped = computed(() => {
	const timeZone = accountTimeZone()
	return hours.value === customExpiry && waitInputTime(at.value, timeZone).gap
		? t('timeZones.skippedTime', { time: at.value.replace('T', ' '), zone: timeZone })
		: undefined
})
</script>
