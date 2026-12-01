<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, placeholder?: string, size?: 'sm' | 'md' }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const { folders, refresh, loaded, path } = useFolders()
if (!loaded.value) refresh().catch(() => {})

const empty = '__empty__'
const emptyLabel = computed(() => props.placeholder ?? t('automations.values.chooseFolder'))
const items = computed(() => [
  { label: emptyLabel.value, value: empty, icon: ctx.value.settings.primary === true ? 'i-lucide-folder-input' : 'i-lucide-library' },
  ...folders.value
    .map(f => ({ label: path(f.id).map(p => p.name).join(' / '), value: f.id, icon: 'i-lucide-folder' }))
    .sort((a, b) => a.label.localeCompare(b.label)),
])

const value = computed({
  get: () => (model.value as { id?: string } | undefined)?.id ?? empty,
  set: (v: string) => {
    model.value = v && v !== empty ? { id: v } : undefined
  },
})
const selected = computed(() => items.value.find(i => i.value === value.value))
</script>

<template>
  <USelectMenu
    :id="id"
    v-model="value"
    :items="items"
    value-key="value"
    :icon="selected?.icon"
    :disabled="ctx.readonly"
    :size="size"
    :search-input="{ placeholder: t('automations.values.searchFolders') }"
    class="w-full"
    data-testid="folder-picker"
  />
</template>
