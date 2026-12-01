<script setup lang="ts">
const props = defineProps<{ connectionId: string | undefined, inherit?: boolean, disabled?: boolean, id?: string }>()
const model = defineModel<string | undefined>()

const { t } = useI18n()
const toast = useToast()
const { catalog, loading, error, refresh, setFeatures, check } = useAiModels(() => props.connectionId)

const INHERIT = '__inherit__'
const typed = ref<string[]>([])

const effective = computed(() => model.value || (props.inherit ? catalog.value?.defaultModel ?? undefined : undefined))
const current = computed(() => catalog.value?.models.find(m => m.id === effective.value))

const items = computed(() => {
  const list: { label: string, value: string, description?: string }[] = []
  if (props.inherit) {
    const fallback = catalog.value?.defaultModel
    list.push({ label: fallback ? t('ai.model.useDefault', { model: fallback }) : t('ai.model.useDefaultUnset'), value: INHERIT })
  }
  const ids = new Set<string>()
  for (const m of catalog.value?.models ?? []) {
    ids.add(m.id)
    list.push({ label: m.name || m.id, value: m.id, description: m.name && m.name !== m.id ? m.id : undefined })
  }
  for (const id of [model.value, ...typed.value]) {
    if (id && !ids.has(id)) {
      ids.add(id)
      list.push({ label: id, value: id })
    }
  }
  return list
})

const selected = computed({
  get: () => model.value || (props.inherit ? INHERIT : undefined),
  set: (v: string | undefined) => { model.value = !v || v === INHERIT ? undefined : v },
})

function create(value: string) {
  const id = value.trim()
  if (!id) return
  typed.value = [...typed.value, id]
  model.value = id
}

const notice = computed(() => {
  if (!props.connectionId) return t('ai.model.noConnection')
  if (error.value && !catalog.value) return t('ai.model.loadError')
  const c = catalog.value
  if (!c) return undefined
  if (c.error && !c.fetchedAt) return t('ai.model.listError', { error: c.error })
  if (c.stale && c.error) return t('ai.model.stale', { error: c.error })
  if (!c.canList) return t('ai.model.cannotList')
  if (model.value && current.value && !current.value.listed) return t('ai.model.notListed')
  if (model.value && !current.value && c.fetchedAt) return t('ai.model.notListed')
  if (!c.fetchedAt) return t('ai.model.neverListed')
  if (props.inherit && !model.value) return t('ai.model.inherits')
  return undefined
})

async function reload() {
  try {
    await refresh()
  }
  catch (e) {
    toast.add({ title: t('ai.model.refreshError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

function override(feature: string) {
  const state = current.value?.features[feature]
  return state?.source === 'user' ? (state.supported ? 'yes' : 'no') : 'auto'
}

const overrideItems = computed(() => (['auto', 'yes', 'no'] as const).map(v => ({ label: t(`ai.model.override.${v}`), value: v })))

async function setOverride(feature: string, value: 'auto' | 'yes' | 'no') {
  if (!effective.value) return
  try {
    await setFeatures(effective.value, { [feature]: value === 'auto' ? null : value === 'yes' })
  }
  catch (e) {
    toast.add({ title: t('ai.model.saveError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const checking = ref(false)
async function runCheck() {
  if (!effective.value) return
  checking.value = true
  try {
    await check(effective.value)
    toast.add({ title: t('ai.model.checkDone'), color: 'success', icon: 'i-lucide-circle-check' })
  }
  catch (e) {
    toast.add({ title: t('ai.model.checkError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    checking.value = false
  }
}

function support(state: AiFeatureState | undefined) {
  if (!state || state.supported === null) return { label: t('ai.support.unknown'), color: 'neutral' as const }
  return state.supported ? { label: t('ai.support.yes'), color: 'success' as const } : { label: t('ai.support.no'), color: 'neutral' as const }
}
</script>

<template>
  <div class="space-y-1 w-full" data-testid="ai-model-picker">
    <div class="flex items-center gap-1">
      <USelectMenu
        :id="id"
        v-model="selected"
        :items="items"
        value-key="value"
        :placeholder="t('ai.model.placeholder')"
        :disabled="disabled || !connectionId"
        :loading="loading"
        :create-item="{ position: 'bottom', when: 'always' }"
        class="flex-1 min-w-0"
        @create="create"
      >
        <template #create-item-label="{ item }">
          {{ t('ai.model.manual', { model: item }) }}
        </template>
      </USelectMenu>
      <UTooltip v-if="catalog?.canList !== false" :text="t('ai.model.refresh')">
        <UButton
          icon="i-lucide-refresh-cw"
          color="neutral"
          variant="ghost"
          :aria-label="t('ai.model.refresh')"
          :loading="loading"
          :disabled="disabled || !connectionId"
          data-testid="ai-model-refresh"
          @click="reload"
        />
      </UTooltip>
      <UPopover v-if="effective && catalog">
        <UTooltip :text="t('ai.model.features')">
          <UButton icon="i-lucide-list-checks" color="neutral" variant="ghost" :aria-label="t('ai.model.features')" data-testid="ai-model-features" />
        </UTooltip>
        <template #content>
          <div class="p-3 space-y-3 w-80">
            <div>
              <p class="text-sm font-medium text-highlighted truncate">
                {{ effective }}
              </p>
              <p class="text-xs text-muted">
                {{ t('ai.model.featuresHelp') }}
              </p>
            </div>
            <ul class="space-y-2">
              <li v-for="f in aiModelFeatures" :key="f" class="flex items-center gap-2 text-sm">
                <div class="flex-1 min-w-0">
                  <div class="flex items-center gap-2">
                    <span class="text-highlighted">{{ t(`ai.features.${f}`) }}</span>
                    <UBadge :label="support(current?.features[f]).label" :color="support(current?.features[f]).color" variant="subtle" size="sm" />
                  </div>
                  <p class="text-xs text-muted">
                    {{ t(`ai.source.${current?.features[f]?.source ?? 'unknown'}`) }}
                  </p>
                </div>
                <USelect
                  v-if="current?.features[f]?.source !== 'connection'"
                  :model-value="override(f)"
                  :items="overrideItems"
                  size="xs"
                  class="w-32"
                  :disabled="disabled"
                  @update:model-value="setOverride(f, $event as 'auto' | 'yes' | 'no')"
                />
              </li>
            </ul>
            <div class="border-t border-default pt-2 space-y-1">
              <UButton size="sm" color="neutral" variant="outline" icon="i-lucide-flask-conical" :label="t('ai.model.check')" :loading="checking" :disabled="disabled" block data-testid="ai-model-check" @click="runCheck" />
              <p class="text-xs text-muted">
                {{ t('ai.model.checkHelp') }}
              </p>
            </div>
          </div>
        </template>
      </UPopover>
    </div>
    <p v-if="notice" class="text-xs text-muted" :class="{ 'text-warning': catalog?.error }">
      {{ notice }}
    </p>
  </div>
</template>
