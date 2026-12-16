<template>
	<AutomationsValueRef
		:id="fieldId"
		ref="picker"
		v-model="model"
		want="content"
		:accepts="accepts"
		:choices="ctx.choices"
		:source-label="ctx.sourceLabel"
		:source-icon="ctx.sourceIcon"
		:raw="raw"
		:disabled="ctx.readonly"
		:size="size"
		:placeholder="t('automations.ai.noImage')"
		:describedby="describedby"
	/>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

defineProps<{ raw?: boolean, size?: 'sm' | 'md', describedby?: string, fieldId?: string, accepts?: string[] }>()
const model = defineModel<string>({ default: '' })
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const picker = ref<{ open: () => void } | null>(null)
defineExpose({ open: () => picker.value?.open() })
</script>
