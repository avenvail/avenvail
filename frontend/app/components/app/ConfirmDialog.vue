<template>
	<UModal v-model:open="open" :title="title" :description="description" :ui="ui">
		<template v-if="$slots.default" #body>
			<slot />
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.cancel') }}
				</UButton>
				<UButton :color="color ?? 'error'" :loading="busy" :disabled="disabled" :data-testid="confirmTestid" @click="emit('confirm')">
					{{ confirmLabel }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
defineProps<{
	title: string
	description?: string
	confirmLabel: string
	/** The confirm button's color: error for destructive actions, the default. */
	color?: 'error' | 'primary'
	busy?: boolean
	disabled?: boolean
	confirmTestid?: string
	ui?: { description?: string }
}>()
const emit = defineEmits<{ confirm: [] }>()
const open = defineModel<boolean>('open', { required: true })
const { t } = useI18n()
</script>
