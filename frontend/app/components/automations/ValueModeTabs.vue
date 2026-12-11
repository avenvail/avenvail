<template>
	<span class="inline-flex items-center gap-1" data-testid="value-mode-tabs" :data-mode="mode">
		<UFieldGroup size="xs" :aria-label="t('automations.values.modeGroup', { name })">
			<UButton
				v-for="m in ordered"
				:key="m"
				:label="title(m)"
				color="neutral"
				:variant="m === mode ? 'soft' : 'ghost'"
				:class="m === mode ? 'text-highlighted' : 'text-muted'"
				:aria-pressed="m === mode"
				:data-testid="`value-mode-${m}`"
				@click="emit('select', m)"
			/>
		</UFieldGroup>
		<AppIconButton
			v-if="mode !== 'literal'"
			icon="i-lucide-code"
			size="xs"
			:variant="raw ? 'soft' : 'ghost'"
			:active="raw"
			:aria-pressed="raw"
			:label="t('automations.values.raw')"
			class="text-muted"
			data-testid="value-raw-toggle"
			@click="emit('raw', !raw)"
		/>
	</span>
</template>

<script setup lang="ts">
import type { ValueMode } from './ValueModeMenu.vue'

const props = defineProps<{ modes: ValueMode[], mode: ValueMode, raw: boolean, name: string, literalLabel?: string }>()
const emit = defineEmits<{ select: [mode: ValueMode], raw: [raw: boolean] }>()
const { t } = useI18n()

const ordered = computed(() => [...props.modes].sort((a, b) => order.indexOf(a) - order.indexOf(b)))
const order: ValueMode[] = ['ref', 'literal', 'template']

function title(mode: ValueMode) {
	if (mode === 'literal') return props.literalLabel ?? t('automations.values.literal')
	return mode === 'ref' ? t('automations.values.reference') : t('automations.values.template')
}
</script>
