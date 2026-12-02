<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

interface OcrLanguages { languages: { code: string, name: string }[], defaultLanguages: string[] }

const props = defineProps<{ id?: string, siblings: Record<string, unknown> }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext> | null>('workflow-field', null)
const { t } = useI18n()

const connectionId = computed(() => (props.siblings.connection as { id?: string } | undefined)?.id)
const { data, status, error } = useAsyncData(
  () => `ocr-languages-${connectionId.value ?? 'none'}`,
  () => connectionId.value ? api<OcrLanguages>(`/api/v1/connections/${connectionId.value}/ocr/languages`) : Promise.resolve(null),
  { watch: [connectionId], server: false },
)

const codes = computed({
  get: () => typeof model.value === 'string' && model.value ? model.value.split(/[+,]/).map(c => c.trim()).filter(Boolean) : [],
  set: (v: string[]) => { model.value = v.length ? v.join('+') : undefined },
})
const items = computed(() => {
  const listed = data.value?.languages ?? []
  const known = new Set(listed.map(l => l.code))
  return [
    ...listed.map(l => ({ label: l.name === l.code ? l.code : `${l.name} (${l.code})`, value: l.code })),
    ...codes.value.filter(c => !known.has(c)).map(c => ({ label: c, value: c })),
  ]
})
const placeholder = computed(() => data.value?.defaultLanguages.length
  ? t('automations.ocr.languagesDefault', { languages: data.value.defaultLanguages.join(' + ') })
  : t('automations.ocr.languagesConnectionDefault'))
const missing = computed(() => data.value ? codes.value.filter(c => !data.value!.languages.some(l => l.code === c)) : [])
</script>

<template>
  <div class="space-y-1" data-testid="ocr-languages">
    <USelectMenu
      v-if="data"
      :id="id"
      v-model="codes"
      :items="items"
      value-key="value"
      multiple
      :placeholder="placeholder"
      :disabled="ctx?.readonly"
      class="w-full"
    />
    <UInput
      v-else
      :id="id"
      :model-value="codes.join('+')"
      :placeholder="t('automations.ocr.languagesConnectionDefault')"
      :disabled="ctx?.readonly"
      :loading="status === 'pending'"
      class="w-full"
      @update:model-value="(v: string | number) => { model = String(v).trim() || undefined }"
    />
    <p v-if="error" class="text-meta text-warning">
      {{ t('automations.ocr.languagesUnavailable') }}
    </p>
    <p v-else-if="missing.length" class="text-meta text-error">
      {{ t('automations.ocr.languagesMissing', { languages: missing.join(', ') }) }}
    </p>
  </div>
</template>
