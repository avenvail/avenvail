<script setup lang="ts">
import '@scalar/api-reference/style.css'

const ApiReference = defineAsyncComponent(() => import('@scalar/api-reference').then(m => m.ApiReference))

const colorMode = useColorMode()

useSeoMeta({
  title: 'API reference',
  description: 'Every endpoint of the Avenvail HTTP API, generated from the code: requests, responses, scopes and errors.',
})

const configuration = computed(() => ({
  url: '/openapi.json',
  layout: 'modern' as const,
  theme: 'none' as const,
  withDefaultFonts: false,
  hideDarkModeToggle: true,
  forceDarkModeState: colorMode.value === 'dark' ? 'dark' as const : 'light' as const,
  hideClientButton: true,
  showDeveloperTools: 'never' as const,
  showToolbar: 'never' as const,
  telemetry: false,
  mcp: { disabled: true },
  agent: { disabled: true },
  documentDownloadType: 'json' as const,
  defaultHttpClient: { targetKey: 'shell' as const, clientKey: 'curl' as const },
  authentication: { preferredSecurityScheme: 'token' },
}))
</script>

<template>
  <div class="api-reference">
    <ClientOnly>
      <ApiReference :configuration="configuration" />
      <template #fallback>
        <div class="mx-auto max-w-3xl px-4 py-16 text-muted">
          Loading the API reference…
        </div>
      </template>
    </ClientOnly>
  </div>
</template>

<style>
.api-reference {
  --scalar-custom-header-height: var(--ui-header-height);
  --scalar-font: var(--font-sans);
  --scalar-font-code: var(--font-mono);
  --scalar-radius: var(--ui-radius);
  --scalar-radius-lg: calc(var(--ui-radius) * 1.5);
  --scalar-radius-xl: calc(var(--ui-radius) * 2);
}

.api-reference .light-mode,
.api-reference .dark-mode {
  --scalar-background-1: var(--ui-bg);
  --scalar-background-2: var(--ui-bg-muted);
  --scalar-background-3: var(--ui-bg-elevated);
  --scalar-background-accent: color-mix(in oklab, var(--ui-primary) 10%, transparent);
  --scalar-color-1: var(--ui-text-highlighted);
  --scalar-color-2: var(--ui-text-toned);
  --scalar-color-3: var(--ui-text-muted);
  --scalar-color-accent: var(--ui-primary);
  --scalar-border-color: var(--ui-border);
  --scalar-sidebar-background-1: var(--ui-bg);
  --scalar-sidebar-color-1: var(--ui-text-highlighted);
  --scalar-sidebar-color-2: var(--ui-text-muted);
  --scalar-sidebar-color-active: var(--ui-primary);
  --scalar-sidebar-item-hover-background: var(--ui-bg-elevated);
  --scalar-sidebar-item-active-background: color-mix(in oklab, var(--ui-primary) 10%, transparent);
  --scalar-sidebar-border-color: var(--ui-border);
  --scalar-sidebar-search-background: var(--ui-bg-muted);
  --scalar-sidebar-search-border-color: var(--ui-border);
  --scalar-button-1: var(--ui-primary);
  --scalar-button-1-color: var(--ui-text-inverted);
  --scalar-button-1-hover: var(--ui-primary);
}
</style>
