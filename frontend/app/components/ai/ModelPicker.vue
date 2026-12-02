<script setup lang="ts">
import type { CommandPaletteItem } from '@nuxt/ui'

const props = defineProps<{
  connectionId?: string
  draft?: ConnectionDraft
  inherit?: boolean
  requiredFeatures?: string[]
  disabled?: boolean
  id?: string
  placeholder?: string
  kind?: AiModelKind
  compact?: boolean
}>()
const model = defineModel<string | undefined>()

const { t } = useI18n()
const toast = useToast()
const stored = useAiModels(() => props.draft ? undefined : props.connectionId)
const draftCatalog = ref<AiCatalog | null>(null)
const draftLoading = ref(false)

const catalog = computed(() => props.draft ? draftCatalog.value : stored.catalog.value)
const loading = computed(() => props.draft ? draftLoading.value : stored.loading.value)
const ready = computed(() => !!props.draft || !!props.connectionId)

const INHERIT = '__inherit__'
const filterable: string[] = ['images', 'structured-output', 'json-mode']

const open = ref(false)
const search = ref('')
const ALL = '__all__'
const provider = ref<string>(ALL)
const required = ref<string[]>([])

watch(() => props.requiredFeatures, (v) => { required.value = [...(v ?? [])] }, { immediate: true })
watch(() => props.draft?.typeId, () => { draftCatalog.value = null })

const kind = computed<AiModelKind>(() => props.kind ?? 'language')
const defaultModel = computed(() => (kind.value === 'decision' ? catalog.value?.defaultDecisionModel : kind.value === 'extraction' ? catalog.value?.defaultExtractionModel : catalog.value?.defaultModel) ?? null)
const effective = computed(() => model.value || (props.inherit ? defaultModel.value ?? undefined : undefined))
const current = computed(() => catalog.value?.models.find(m => m.id === effective.value))
const models = computed(() => (catalog.value?.models ?? []).filter(m => fitsKind(m, kind.value)))

function providerOf(id: string) {
  const i = id.indexOf('/')
  return i > 0 ? id.slice(0, i) : ''
}

const providers = computed(() => [...new Set(models.value.map(m => providerOf(m.id)).filter(Boolean))].sort())
const grouped = computed(() => providers.value.length > 1)
const offered = computed(() => filterable.filter(f => catalog.value?.connectionFeatures.includes(f) && (kind.value === 'language' || f === 'images')))

function state(m: AiModelItem | undefined, feature: string) {
  return m?.features[feature]?.supported ?? null
}

function contextLabel(m: AiModelItem) {
  return m.contextTokens ? t('ai.model.context', { n: compactNumber(m.contextTokens) }) : ''
}

function compactNumber(n: number) {
  return n >= 1_000_000 ? `${+(n / 1_000_000).toFixed(1)}M` : n >= 1000 ? `${Math.round(n / 1000)}K` : `${n}`
}

function summary(m: AiModelItem) {
  const parts = [contextLabel(m), ...offered.value.filter(f => state(m, f) === true).map(f => t(`ai.features.${f}`))]
  const unknown = required.value.filter(f => state(m, f) === null).map(f => t(`ai.features.${f}`))
  if (unknown.length) parts.push(t('ai.model.unknownFeatures', { features: unknown.join(', ') }))
  return parts.filter(Boolean).join(' · ')
}

const visible = computed(() => models.value.filter(m =>
  (provider.value === ALL || providerOf(m.id) === provider.value)
  && required.value.every(f => state(m, f) !== false)))

const hidden = computed(() => models.value.length - visible.value.length)

const groups = computed(() => {
  const toItem = (m: AiModelItem) => ({
    id: m.id,
    label: m.name || m.id,
    suffix: m.name && m.name !== m.id ? m.id : undefined,
    description: summary(m) || undefined,
    active: m.id === model.value,
  })
  const list: { id: string, label?: string, items: ReturnType<typeof toItem>[], ignoreFilter?: boolean }[] = []
  if (props.inherit) {
    list.push({
      id: 'default',
      items: [{
        id: INHERIT,
        label: t('ai.model.useDefault'),
        suffix: undefined,
        description: defaultModel.value ? t('ai.model.defaultIs', { model: defaultModel.value }) : t('ai.model.noDefault'),
        active: !model.value,
      }],
    })
  }
  if (grouped.value && provider.value === ALL) {
    for (const p of providers.value) {
      const items = visible.value.filter(m => providerOf(m.id) === p).map(toItem)
      if (items.length) list.push({ id: `p:${p}`, label: p, items })
    }
    const rest = visible.value.filter(m => !providerOf(m.id)).map(toItem)
    if (rest.length) list.push({ id: 'p:', label: t('ai.model.otherModels'), items: rest })
  }
  else if (visible.value.length) {
    list.push({ id: 'models', label: props.inherit ? t('ai.model.models') : undefined, items: visible.value.map(toItem) })
  }
  const typed = search.value.trim()
  if (typed && !models.value.some(m => m.id === typed)) {
    list.push({ id: 'manual', ignoreFilter: true, items: [{ id: typed, label: t('ai.model.manual', { model: typed }), suffix: undefined, description: t('ai.model.manualHelp'), active: false }] })
  }
  return list
})

function pick(item: CommandPaletteItem) {
  const id = (item as { id?: string }).id
  if (!id) return
  model.value = id === INHERIT ? undefined : id
  open.value = false
  search.value = ''
}

async function refresh() {
  try {
    if (props.draft) {
      draftLoading.value = true
      draftCatalog.value = await api<AiCatalog>('/api/v1/connections/draft/models', { method: 'POST', body: props.draft })
    }
    else {
      await stored.refresh()
    }
  }
  catch (e) {
    toast.add({ title: t('ai.model.refreshError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    draftLoading.value = false
  }
}

watch(open, (value) => {
  if (!value) return
  const c = catalog.value
  if (!loading.value && (props.draft ? !c : c && c.canList && !c.fetchedAt && !c.error)) refresh()
})

const listed = computed(() => !!catalog.value?.fetchedAt)
const notListed = computed(() => !!model.value && listed.value && !models.value.some(m => m.id === model.value && m.listed))
const missingFeatures = computed(() => effective.value ? required.value.filter(f => state(current.value, f) === false) : [])

const status = computed(() => {
  const c = catalog.value
  if (!c) return null
  if (c.error && c.fetchedAt) return { text: t('ai.model.stale', { time: formatRelative(c.fetchedAt) }), warn: true, detail: c.error }
  if (c.error) return { text: t('ai.model.listError'), warn: true, detail: c.error }
  if (!c.canList) return { text: t('ai.model.cannotList'), warn: false }
  if (c.fetchedAt) return { text: t('ai.model.listed', { n: c.models.filter(m => m.listed).length, time: formatRelative(c.fetchedAt) }), warn: false }
  return { text: t('ai.model.neverListed'), warn: false }
})

const triggerLabel = computed(() => {
  if (model.value) return current.value?.name || model.value
  if (props.inherit) return defaultModel.value && !props.compact ? t('ai.model.inheritValue', { model: defaultModel.value }) : t('ai.model.useDefault')
  return ''
})
const effectiveNote = computed(() => {
  if (!props.compact || !effective.value) return ''
  return model.value && (current.value?.name || model.value) === model.value ? '' : effective.value
})
const supportIcon = (f: string) => state(current.value, f) === true ? 'i-lucide-check' : state(current.value, f) === false ? 'i-lucide-x' : 'i-lucide-circle-help'
const supportText = (f: string) => t(`ai.support.${state(current.value, f) === true ? 'yes' : state(current.value, f) === false ? 'no' : 'unknown'}`)
</script>

<template>
  <div class="space-y-1.5 w-full" data-testid="ai-model-picker">
    <UPopover v-model:open="open" :content="{ align: 'start', side: 'bottom' }" :ui="{ content: 'w-[min(30rem,calc(100vw-2rem))] max-h-[min(30rem,var(--reka-popover-content-available-height))] flex flex-col' }">
      <UButton
        :id="id"
        color="neutral"
        variant="outline"
        block
        :disabled="disabled || !ready"
        :icon="model || !inherit ? 'i-lucide-cpu' : 'i-lucide-link-2'"
        trailing-icon="i-lucide-chevrons-up-down"
        class="justify-between font-normal"
        :ui="{ trailingIcon: 'text-dimmed ms-auto' }"
        :aria-label="t('ai.model.choose')"
        data-testid="ai-model-trigger"
      >
        <span v-if="triggerLabel" class="truncate" :class="{ 'text-muted': !model }">{{ triggerLabel }}</span>
        <span v-else class="truncate text-dimmed">{{ ready ? placeholder || t('ai.model.placeholder') : t('ai.model.noConnection') }}</span>
      </UButton>
      <template #content>
        <div class="flex flex-col min-h-0 flex-1">
          <div v-if="grouped || offered.length" class="flex flex-wrap items-center gap-1.5 px-2 pt-2" data-testid="ai-model-filters">
            <USelect
              v-if="grouped"
              v-model="provider"
              :items="[{ label: t('ai.model.allProviders'), value: ALL }, ...providers.map(p => ({ label: p, value: p }))]"
              size="xs"
              class="w-40"
              :aria-label="t('ai.model.provider')"
            />
            <div v-if="offered.length" role="group" :aria-label="t('ai.model.requires')" class="flex flex-wrap gap-1">
              <UButton
                v-for="f in offered"
                :key="f"
                :label="t(`ai.features.${f}`)"
                size="xs"
                color="neutral"
                :variant="required.includes(f) ? 'soft' : 'ghost'"
                :icon="required.includes(f) ? 'i-lucide-check' : undefined"
                :aria-pressed="required.includes(f)"
                @click="required = required.includes(f) ? required.filter(x => x !== f) : [...required, f]"
              />
            </div>
          </div>
          <UCommandPalette
            v-model:search-term="search"
            :groups="groups"
            :fuse="{ resultLimit: 1000 }"
            preserve-group-order
            :placeholder="t('ai.model.search')"
            :loading="loading"
            :close="false"
            class="min-h-0 flex-1"
            :ui="{ input: '[&>input]:h-10', itemDescription: 'truncate', itemLabelSuffix: 'font-mono text-xs' }"
            @update:model-value="pick"
          >
            <template #empty>
              <p class="py-6 text-center text-sm text-muted">
                {{ loading ? t('ai.model.loading') : t('ai.model.empty') }}
              </p>
            </template>
          </UCommandPalette>
          <div class="flex items-center gap-2 border-t border-default px-3 py-2 text-meta">
            <span class="flex-1 min-w-0 truncate" :class="status?.warn ? 'text-warning' : 'text-muted'" :title="status?.detail">
              {{ status?.text }}<template v-if="hidden"> · {{ t('ai.model.hidden', hidden) }}</template>
            </span>
            <UButton
              v-if="catalog?.canList !== false"
              size="xs"
              color="neutral"
              variant="ghost"
              icon="i-lucide-refresh-cw"
              :label="t('ai.model.refresh')"
              :loading="loading"
              data-testid="ai-model-refresh"
              @click="refresh"
            />
          </div>
        </div>
      </template>
    </UPopover>

    <div v-if="compact && (effectiveNote || (effective && offered.length))" class="flex items-center gap-1 min-w-0 text-meta text-muted" data-testid="ai-model-resolved">
      <span v-if="effectiveNote" class="font-mono truncate" :title="effectiveNote">{{ effectiveNote }}</span>
      <UPopover v-if="effective && offered.length" :content="{ align: 'start' }">
        <UButton icon="i-lucide-info" size="xs" color="neutral" variant="ghost" class="-my-1" :aria-label="t('ai.model.details', { model: effective })" data-testid="ai-model-details" />
        <template #content>
          <div class="p-3 w-64 space-y-2 text-sm">
            <p class="font-medium text-highlighted truncate">
              {{ current?.name || effective }}
            </p>
            <p v-if="current?.contextTokens" class="text-meta text-muted">
              {{ contextLabel(current) }}
            </p>
            <ul class="space-y-1">
              <li v-for="f in offered" :key="f" class="flex items-center gap-2 text-meta">
                <UIcon :name="supportIcon(f)" class="size-3.5 shrink-0" :class="state(current, f) === null ? 'text-dimmed' : state(current, f) ? 'text-success' : 'text-error'" />
                <span class="flex-1 text-default">{{ t(`ai.features.${f}`) }}</span>
                <span class="text-dimmed" :title="t(`ai.source.${current?.features[f]?.source ?? 'unknown'}`)">{{ supportText(f) }}</span>
              </li>
            </ul>
          </div>
        </template>
      </UPopover>
    </div>
    <p v-if="inherit && !model && ready && (!compact || !defaultModel)" class="text-meta" :class="defaultModel ? 'text-muted' : 'text-warning'" :data-testid="compact ? 'ai-model-no-default' : 'ai-model-resolved'">
      {{ defaultModel ? t('ai.model.resolved', { model: defaultModel }) : t('ai.model.noDefaultHelp') }}
    </p>
    <p v-if="notListed" class="text-meta text-warning flex items-start gap-1">
      <UIcon name="i-lucide-triangle-alert" class="size-3.5 shrink-0 mt-0.5" />
      {{ t('ai.model.notListed') }}
    </p>
    <p v-if="missingFeatures.length" class="text-meta text-warning flex items-start gap-1">
      <UIcon name="i-lucide-triangle-alert" class="size-3.5 shrink-0 mt-0.5" />
      {{ t('ai.model.lacks', { features: missingFeatures.map(f => t(`ai.features.${f}`)).join(', ') }) }}
    </p>
    <ul v-if="!compact && effective && offered.length" class="flex flex-wrap gap-x-3 gap-y-0.5 text-meta text-muted" data-testid="ai-model-features">
      <li v-if="current?.contextTokens">
        {{ contextLabel(current) }}
      </li>
      <li v-for="f in offered" :key="f" class="inline-flex items-center gap-1" :title="t(`ai.source.${current?.features[f]?.source ?? 'unknown'}`)">
        <UIcon
          :name="state(current, f) === true ? 'i-lucide-check' : state(current, f) === false ? 'i-lucide-x' : 'i-lucide-circle-help'"
          class="size-3.5"
          :class="{ 'text-dimmed': state(current, f) === null }"
        />
        <span :class="{ 'line-through': state(current, f) === false }">{{ t(`ai.features.${f}`) }}</span>
        <span class="sr-only">{{ t(`ai.support.${state(current, f) === true ? 'yes' : state(current, f) === false ? 'no' : 'unknown'}`) }}</span>
      </li>
    </ul>
  </div>
</template>
