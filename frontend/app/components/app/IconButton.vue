<template>
	<UTooltip :text="tooltip ?? label" :kbds="kbds" :disabled="tooltipDisabled">
		<UButton v-bind="$attrs" :icon="icon" :aria-label="label" :color="color" :variant="variant" />
	</UTooltip>
</template>

<script setup lang="ts">
import type { ButtonProps, KbdProps } from '@nuxt/ui'

defineOptions({ inheritAttrs: false })

interface Props extends /* @vue-ignore */ Omit<ButtonProps, 'icon' | 'label' | 'color' | 'variant'> {
	icon: string
	/** The accessible name, also shown as the tooltip unless `tooltip` is set. */
	label: string
	/** Tooltip text when it should be shorter than the accessible name. */
	tooltip?: string
	kbds?: KbdProps['value'][]
	tooltipDisabled?: boolean
	color?: ButtonProps['color']
	variant?: ButtonProps['variant']
}

const { color = 'neutral', variant = 'ghost' } = defineProps<Props>()
</script>
