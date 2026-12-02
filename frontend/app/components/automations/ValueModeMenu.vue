<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

export type ValueMode = 'literal' | 'ref' | 'template'

const props = defineProps<{ modes: ValueMode[], mode: ValueMode, raw: boolean, name: string, literalLabel?: string, size?: 'xs' | 'sm' | 'md' }>()
const emit = defineEmits<{ select: [mode: ValueMode], raw: [raw: boolean] }>()
const { t } = useI18n()

const icons: Record<ValueMode, string> = { literal: 'i-lucide-type', ref: 'i-lucide-braces', template: 'i-lucide-text-cursor-input' }

function title(mode: ValueMode) {
  if (mode === 'literal') return props.literalLabel ?? t('automations.values.literal')
  return mode === 'ref' ? t('automations.values.reference') : t('automations.values.template')
}

const items = computed<DropdownMenuItem[][]>(() => [
  props.modes.map(m => ({
    type: 'checkbox' as const,
    label: title(m),
    description: t(`automations.values.modeHelp.${m}`),
    icon: icons[m],
    checked: props.mode === m,
    onUpdateChecked: () => emit('select', m),
  })),
  ...(props.mode !== 'literal'
    ? [[{
        type: 'checkbox' as const,
        label: t('automations.values.raw'),
        icon: 'i-lucide-code',
        checked: props.raw,
        onUpdateChecked: (v: boolean) => emit('raw', v),
      }]]
    : []),
])
</script>

<template>
  <UDropdownMenu :items="items" :content="{ align: 'start' }" :ui="{ content: 'w-72', itemDescription: 'whitespace-normal' }">
    <UTooltip :text="title(mode)">
      <UButton
        :icon="raw && mode !== 'literal' ? 'i-lucide-code' : icons[mode]"
        color="neutral"
        :variant="size === 'xs' ? 'ghost' : 'outline'"
        :size="size ?? 'md'"
        square
        :aria-label="t('automations.values.mode', { name, mode: title(mode) })"
        class="shrink-0 text-muted"
        data-testid="value-mode"
        :data-mode="mode"
      />
    </UTooltip>
  </UDropdownMenu>
</template>
