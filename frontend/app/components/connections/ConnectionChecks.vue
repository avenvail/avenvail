<script setup lang="ts">
defineProps<{ checks: ConnectionCheck[] }>()

const { t, te } = useI18n()
const { featureName } = useConnections()

const styles: Record<CheckStatus, StatusStyle> = {
  passed: { color: 'success', icon: 'i-lucide-circle-check' },
  warning: { color: 'warning', icon: 'i-lucide-triangle-alert' },
  failed: { color: 'error', icon: 'i-lucide-circle-x' },
  skipped: { color: 'neutral', icon: 'i-lucide-circle-minus' },
}

function name(check: ConnectionCheck) {
  if (check.id.startsWith('feature:')) {
    const [capability = '', feature = ''] = check.id.slice('feature:'.length).split('/')
    return t('connections.checks.feature', { name: featureName(capability, feature) })
  }
  const key = `connections.checks.${check.id}`
  return te(key) ? t(key) : check.name
}
</script>

<template>
  <ul class="space-y-1.5 text-sm" data-testid="connection-checks">
    <li v-for="check in checks" :key="check.id" class="flex items-start gap-2" :data-testid="`check-${check.id}`" :data-status="check.status">
      <UIcon :name="styles[check.status].icon" class="size-4 shrink-0 mt-0.5" :class="statusText[styles[check.status].color]" />
      <div class="min-w-0">
        <span class="text-highlighted">{{ name(check) }}</span>
        <span class="text-muted"> · {{ t(`connections.checkStatus.${check.status}`) }}</span>
        <span v-if="check.optional" class="text-muted"> · {{ t('connections.checkOptional') }}</span>
        <p v-if="check.message" class="text-muted break-words">
          {{ check.message }}
        </p>
      </div>
    </li>
  </ul>
</template>
