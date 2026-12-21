<template>
	<div ref="root" class="w-32">
		<UInputTime
			:id="id"
			v-model="model"
			:disabled="disabled"
			:size="size"
			:color="invalid ? 'error' : undefined"
			:highlight="invalid"
			:aria-invalid="invalid || undefined"
			:aria-label="t('automations.values.time')"
			:aria-describedby="describedby"
			class="w-full"
		>
			<template v-if="model && clearable" #trailing>
				<AppIconButton icon="i-lucide-x" :label="t('automations.values.clearTime')" variant="link" size="sm" class="px-0" :disabled="disabled" @click="model = undefined" />
			</template>
		</UInputTime>
	</div>
</template>

<script setup lang="ts">
import type { Time } from '@internationalized/date'
import { formFieldInjectionKey } from '@nuxt/ui/composables/useFormField'

/** The time half of DateOrTime, kept out of the form field so its id doesn't replace the date's as the label's target. */
const { clearable = true } = defineProps<{ id?: string, disabled?: boolean, size?: 'sm' | 'md', describedby?: string, clearable?: boolean, invalid?: boolean }>()
const model = defineModel<Time | undefined>()
const { t } = useI18n()
provide(formFieldInjectionKey, undefined)

const root = useTemplateRef<HTMLElement>('root')

defineExpose({
	focus: () => root.value?.querySelector<HTMLElement>('[role="spinbutton"]')?.focus(),
})
</script>
