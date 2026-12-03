<script setup lang="ts">
const props = defineProps<{ status: FileAutomationStatus, overlay?: boolean }>()

const { t } = useI18n()

const look = computed(() => ({
  running: { icon: 'i-lucide-loader-circle', color: 'text-muted animate-spin motion-reduce:animate-none' },
  attention: { icon: 'i-lucide-hand', color: 'text-warning' },
  failed: { icon: 'i-lucide-circle-alert', color: 'text-error' },
})[props.status.state])

const label = computed(() => props.status.state === 'running'
  ? t('files.automation.running', { n: props.status.running }, props.status.running)
  : t(`files.automation.${props.status.state}`))
</script>

<template>
  <UTooltip :text="label">
    <span
      role="img" :aria-label="label" :data-state="status.state" data-testid="file-automation"
      :class="overlay ? 'grid place-items-center size-7 rounded-md bg-default/90 shadow-sm ring ring-default' : 'inline-grid place-items-center shrink-0'"
    >
      <UIcon :name="look.icon" class="size-4" :class="look.color" />
    </span>
  </UTooltip>
</template>
