<template>
	<UInput v-if="custom" :id="id" v-model="model" :disabled="disabled" :size="size" class="w-full font-mono" />
	<UFieldGroup v-else :size="size" class="w-full">
		<UInputNumber :id="id" v-model="amount" :min="1" :placeholder="placeholder" :disabled="disabled" class="flex-1" :increment="false" :decrement="false" />
		<USelect :model-value="unit" :items="unitItems" :disabled="disabled" class="w-28" :aria-label="t('automations.values.unit')" @update:model-value="setUnit($event as DurationUnit)" />
	</UFieldGroup>
</template>

<script setup lang="ts">
const props = defineProps<{ id?: string, placeholder?: string, disabled?: boolean, size?: 'sm' | 'md', defaultUnit?: string }>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()

const parsed = computed(() => model.value ? readDuration(model.value) : null)
const custom = computed(() => !!model.value && !parsed.value)
const fallbackUnit = () => props.defaultUnit && Object.hasOwn(durationUnits, props.defaultUnit) ? props.defaultUnit as DurationUnit : 'days'
const unit = ref<DurationUnit>(parsed.value?.unit ?? fallbackUnit())
watch(parsed, (p) => { if (p) unit.value = p.unit })
watch(() => props.defaultUnit, () => { if (!parsed.value) unit.value = fallbackUnit() })

const amount = computed({
	get: () => parsed.value?.amount,
	set: (v: number | undefined | null) => { model.value = v ? isoDuration(v, unit.value) : '' },
})

function setUnit(u: DurationUnit) {
	unit.value = u
	if (parsed.value) model.value = isoDuration(parsed.value.amount, u)
}

const unitItems = computed(() => (Object.keys(durationUnits) as DurationUnit[]).map(u => ({ label: t(`automations.values.units.${u}`), value: u })))
</script>
