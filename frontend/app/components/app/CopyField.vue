<template>
	<div class="flex gap-2">
		<UInput
			:model-value="value"
			readonly
			class="flex-1 min-w-0"
			:ui="{ base: 'font-mono text-code' }"
			:aria-label="label"
			:data-testid="testid"
			@focus="($event.target as HTMLInputElement).select()"
		/>
		<AppIconButton icon="i-lucide-copy" variant="outline" :label="copyLabel ?? t('common.copy')" @click="copy" />
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ value: string, label: string, copyLabel?: string, copiedTitle?: string, testid?: string }>()
const { t } = useI18n()
const toast = useToast()

async function copy() {
	try {
		await navigator.clipboard.writeText(props.value)
		toast.add({ title: props.copiedTitle ?? t('common.copied'), color: 'success', icon: 'i-lucide-check' })
	}
	catch {
		toast.add({ title: t('fileDetail.copyError'), description: props.value, color: 'warning', icon: 'i-lucide-clipboard-x' })
	}
}
</script>
