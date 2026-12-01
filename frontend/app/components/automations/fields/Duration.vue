<script setup lang="ts">
const props = defineProps<{ id?: string, placeholder?: string, disabled?: boolean, size?: 'sm' | 'md' }>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()

type Unit = 'minutes' | 'hours' | 'days'
const units: Record<Unit, [string, number]> = { minutes: ['M', 60], hours: ['H', 3600], days: ['D', 86400] }

function parse(iso: string): { amount: number, unit: Unit } | null {
  const m = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?)?$/.exec(iso)
  if (!m || iso === 'P') return null
  const seconds = Number(m[1] ?? 0) * 86400 + Number(m[2] ?? 0) * 3600 + Number(m[3] ?? 0) * 60
  if (seconds % 86400 === 0) return { amount: seconds / 86400, unit: 'days' }
  if (seconds % 3600 === 0) return { amount: seconds / 3600, unit: 'hours' }
  return { amount: seconds / 60, unit: 'minutes' }
}

const parsed = computed(() => model.value ? parse(model.value) : null)
const custom = computed(() => !!model.value && !parsed.value)
const unit = ref<Unit>(parsed.value?.unit ?? 'days')
watch(parsed, p => { if (p) unit.value = p.unit })

function iso(amount: number, u: Unit) {
  return u === 'days' ? `P${amount}D` : `PT${amount}${units[u][0]}`
}

const amount = computed({
  get: () => parsed.value?.amount,
  set: (v: number | undefined | null) => { model.value = v ? iso(v, unit.value) : '' },
})

function setUnit(u: Unit) {
  unit.value = u
  if (parsed.value) model.value = iso(parsed.value.amount, u)
}

const unitItems = computed(() => (Object.keys(units) as Unit[]).map(u => ({ label: t(`automations.values.units.${u}`), value: u })))
</script>

<template>
  <UInput v-if="custom" :id="id" v-model="model" :disabled="disabled" :size="size" class="w-full font-mono" />
  <UFieldGroup v-else :size="size" class="w-full">
    <UInputNumber :id="id" v-model="amount" :min="1" :placeholder="placeholder" :disabled="disabled" class="flex-1" :increment="false" :decrement="false" />
    <USelect :model-value="unit" :items="unitItems" :disabled="disabled" class="w-28" :aria-label="t('automations.values.unit')" @update:model-value="setUnit($event as Unit)" />
  </UFieldGroup>
</template>
