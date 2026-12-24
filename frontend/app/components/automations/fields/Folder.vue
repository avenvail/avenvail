<template>
	<USelectMenu
		:id="id"
		v-model="value"
		:items="items"
		value-key="value"
		:icon="selected?.icon"
		:disabled="ctx.readonly || creating"
		:size="size"
		:search-input="{ placeholder: t('folders.searchOrCreate') }"
		:create-item="{ position: 'bottom', when: 'always' }"
		:loading="creating"
		class="w-full"
		data-testid="folder-picker"
		@create="createFolder"
	>
		<template #create-item-label="{ item }">
			{{ t('folders.createNamed', { name: item }) }}
		</template>
	</USelectMenu>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema?: SettingSchema, placeholder?: string, size?: 'sm' | 'md' }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const { folders, ensure, path } = useFolders()
ensure().catch(() => {})

const catalogue = useWorkflowNodes()

const empty = '__empty__'
const original = '__original__'
const emptyLabel = computed(() => props.placeholder ?? t('automations.values.chooseFolder'))
const originalKey = computed(() => props.schema?.['x-editor'] === 'folder' ? props.schema['x-editor-with']?.[0] : undefined)
const usesOriginal = computed(() => !!originalKey.value && ctx.value.settings[originalKey.value] === true)
// Saving the upload or replacing the original already keeps its folder when none is chosen.
const keepsFolder = computed(() => ctx.value.settings.primary === true || ctx.value.settings.replace === true)
const originalItem = computed(() => {
	const key = originalKey.value
	const schema = key ? ctx.value.node?.settings.properties?.[key] : undefined
	if (!key || !schema || (keepsFolder.value && !usesOriginal.value)) return []
	return [{ label: catalogue.settingTitle(ctx.value.node, [key], schema), value: original, icon: 'i-lucide-folder-sync' }]
})
const items = computed(() => [
	{ label: emptyLabel.value, value: empty, icon: keepsFolder.value ? 'i-lucide-folder-input' : 'i-lucide-library' },
	...originalItem.value,
	...folders.value
		.map(f => ({ label: path(f.id).map(p => p.name).join(' / '), value: f.id, icon: 'i-lucide-folder' }))
		.sort((a, b) => a.label.localeCompare(b.label)),
])

const value = computed({
	get: () => usesOriginal.value ? original : (model.value as { id?: string } | undefined)?.id ?? empty,
	set: (v: string) => {
		model.value = v && v !== empty && v !== original ? { id: v } : undefined
		if (originalKey.value && (v === original) !== usesOriginal.value) ctx.value.update(originalKey.value, v === original ? true : undefined)
	},
})
const { creating, createFolder } = useCreateFolder((id) => { value.value = id }, inject(stepEditorOpenKey, null))
const selected = computed(() => items.value.find(i => i.value === value.value))
</script>
