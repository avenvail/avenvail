<script setup lang="ts">
import { formFieldInjectionKey } from '@nuxt/ui/composables/useFormField'
import { markdownFit } from '~/editor/markdown'

const props = withDefaults(defineProps<{
  title: string
  choices: ValueChoice[]
  sourceLabel: (source: string) => string
  sourceIcon?: (source: string) => string | undefined
  format?: TextFormat
  tokens?: boolean
  multiline?: boolean
  maxLength?: number
  placeholder?: string
  startInSource?: boolean
}>(), { format: 'plain', tokens: true })
const open = defineModel<boolean>('open', { default: false })
const model = defineModel<string>({ default: '' })
const emit = defineEmits<{ applied: [] }>()
const { t } = useI18n()

provide(formFieldInjectionKey, undefined)

const draft = ref('')
const tab = ref<'visual' | 'source'>('visual')
const previewOpen = ref(false)
const confirming = ref(false)
const visualBlocked = ref(false)
const input = ref<{ insert: (path: string) => void, focus: () => void } | null>(null)
const textarea = ref<{ textareaRef?: HTMLTextAreaElement } | null>(null)

const markdown = computed(() => props.format === 'markdown')
const dirty = computed(() => draft.value !== model.value)

watch(open, (value) => {
  if (!value) return
  draft.value = model.value ?? ''
  confirming.value = false
  visualBlocked.value = markdown.value && markdownFit(draft.value, props.tokens) === 'unsupported'
  tab.value = props.startInSource || visualBlocked.value ? 'source' : 'visual'
  previewOpen.value = tab.value === 'source' && props.format !== 'json'
}, { immediate: true })

function setTab(next: 'visual' | 'source') {
  if (next === tab.value) return
  if (next === 'visual' && markdown.value) {
    visualBlocked.value = markdownFit(draft.value, props.tokens) === 'unsupported'
    if (visualBlocked.value) return
  }
  tab.value = next
}

const tabs = computed(() => [
  { label: t('automations.template.expanded.visual'), value: 'visual', icon: 'i-lucide-eye', disabled: visualBlocked.value },
  { label: t('automations.template.expanded.source'), value: 'source', icon: 'i-lucide-code' },
])

const tokenInfo = useTemplateTokens(() => props.choices, props.sourceLabel, props.sourceIcon)
const issues = computed(() => {
  const list: string[] = []
  const text = draft.value
  if (props.tokens && hasUnclosedPlaceholder(text)) list.push(t('automations.template.issues.unclosed'))
  if (props.maxLength && text.length > props.maxLength) list.push(t('automations.template.issues.tooLong', { max: props.maxLength }))
  if (props.tokens) {
    const states = splitTemplate(text).filter(s => 'expression' in s).map(s => tokenInfo.describe((s as { expression: string }).expression).state)
    const missing = states.filter(s => s === 'missing').length
    const invalid = states.filter(s => s === 'invalid').length
    if (missing) list.push(t('automations.template.issues.missing', missing))
    if (invalid) list.push(t('automations.template.issues.invalid', invalid))
  }
  return list
})

const length = computed(() => props.maxLength
  ? t('automations.template.expanded.lengthOf', { count: draft.value.length, max: props.maxLength })
  : t('automations.template.expanded.length', { count: draft.value.length }))

const previewFormat = computed<TextFormat>(() => markdown.value && visualBlocked.value ? 'plain' : props.format)

function insert(path: string) {
  if (tab.value === 'visual') {
    input.value?.insert(path)
    return
  }
  const el = textarea.value?.textareaRef
  const expression = expressionFor(path)
  const start = el?.selectionStart ?? draft.value.length
  const end = el?.selectionEnd ?? start
  draft.value = draft.value.slice(0, start) + expression + draft.value.slice(end)
  nextTick(() => {
    el?.focus()
    el?.setSelectionRange(start + expression.length, start + expression.length)
  })
}

function apply() {
  model.value = draft.value
  open.value = false
  emit('applied')
}

function requestClose() {
  if (dirty.value) confirming.value = true
  else open.value = false
}

function discard() {
  confirming.value = false
  open.value = false
}

function isolate(e: KeyboardEvent) {
  if (e.key !== 'Escape') e.stopPropagation()
}
</script>

<template>
  <UModal
    v-model:open="open"
    :dismissible="false"
    :title="title"
    :description="t('automations.template.expanded.valuesHelp')"
    :ui="{
      content: 'sm:max-w-[min(1200px,calc(100vw-2rem))] w-full h-[min(760px,calc(100dvh-2rem))] flex flex-col',
      header: 'flex items-center gap-3 px-4 py-3 sm:px-4',
      body: 'flex-1 min-h-0 p-0 sm:p-0',
      footer: 'px-4 py-3 sm:px-4',
      description: 'sr-only',
    }"
    :content="{ 'data-testid': 'template-expanded' } as Record<string, string>"
    @close:prevent="requestClose"
  >
    <template #header>
      <h2 class="min-w-0 truncate text-base font-semibold text-highlighted">
        {{ title }}
      </h2>
      <UBadge v-if="format !== 'plain'" color="neutral" variant="subtle" size="sm" class="hidden sm:inline-flex" data-testid="template-format">
        {{ t(`automations.template.formats.${format}`) }}
      </UBadge>
      <span class="flex-1" />
      <UTabs
        :model-value="tab"
        :items="tabs"
        :content="false"
        size="xs"
        class="w-auto"
        data-testid="template-tabs"
        @update:model-value="setTab($event as 'visual' | 'source')"
      />
      <UButton icon="i-lucide-x" color="neutral" variant="ghost" size="sm" :aria-label="t('automations.template.expanded.cancel')" @click="requestClose" />
    </template>

    <template #body>
      <div class="grid h-full min-h-0 grid-rows-[1fr_auto] md:grid-rows-1 md:grid-cols-[1fr_300px]" @keydown="isolate">
        <div class="flex min-h-0 min-w-0 flex-col gap-3 overflow-y-auto p-4">
          <UAlert v-if="visualBlocked" color="warning" variant="subtle" icon="i-lucide-triangle-alert" :description="t('automations.template.fit.unsupported')" data-testid="template-fit" class="shrink-0" />
          <div class="min-h-48 flex-1">
            <AutomationsTemplateInput
              v-if="tab === 'visual'"
              ref="input"
              v-model="draft"
              :choices="choices"
              :source-label="sourceLabel"
              :source-icon="sourceIcon"
              :format="format"
              :tokens="tokens"
              :multiline="multiline"
              :placeholder="placeholder"
              :label="title"
              variant="expanded"
              class="h-full"
            />
            <UTextarea
              v-else
              ref="textarea"
              v-model="draft"
              :placeholder="placeholder"
              :aria-label="title"
              class="h-full w-full"
              :ui="{ root: 'h-full', base: 'h-full resize-none font-mono text-xs leading-5' }"
              autofocus
              data-testid="template-source"
            />
          </div>
          <div v-if="format !== 'json'" class="shrink-0 rounded-md border border-default">
            <UButton
              :icon="previewOpen ? 'i-lucide-chevron-down' : 'i-lucide-chevron-right'"
              :label="t('automations.template.expanded.preview')"
              color="neutral"
              variant="ghost"
              size="sm"
              block
              class="justify-start"
              :aria-expanded="previewOpen"
              data-testid="template-preview-toggle"
              @click="previewOpen = !previewOpen"
            />
            <div v-if="previewOpen" class="max-h-48 overflow-y-auto border-t border-default p-2 space-y-1" data-testid="template-preview">
              <p class="text-meta text-muted">
                {{ t('automations.template.expanded.previewHelp') }}
              </p>
              <AutomationsTemplateInput
                v-if="draft"
                :key="previewFormat"
                :model-value="draft"
                :choices="choices"
                :source-label="sourceLabel"
                :source-icon="sourceIcon"
                :format="previewFormat"
                :tokens="tokens"
                :label="t('automations.template.expanded.preview')"
                multiline
                disabled
                preview
                class="ring-0! opacity-100!"
              />
              <p v-else class="text-sm text-dimmed">
                {{ t('automations.template.expanded.previewEmpty') }}
              </p>
            </div>
          </div>
        </div>
        <aside v-if="tokens" class="flex min-h-0 max-h-48 md:max-h-none flex-col border-t md:border-t-0 md:border-s border-default" :aria-label="t('automations.template.expanded.values')" data-testid="template-values">
          <p class="px-3 pt-3 pb-1 text-xs font-medium text-muted">
            {{ t('automations.template.expanded.values') }}
          </p>
          <div class="min-h-0 flex-1">
            <AutomationsValueTree panel :choices="choices" want="any" :source-label="sourceLabel" @pick="insert" />
          </div>
        </aside>
      </div>
    </template>

    <template #footer>
      <div class="flex w-full flex-wrap items-center gap-3">
        <span class="text-sm text-muted tabular-nums" data-testid="template-length">{{ length }}</span>
        <span v-if="issues.length" class="flex min-w-0 items-center gap-1 text-sm text-warning" data-testid="template-issues">
          <UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0" />
          <span class="truncate">{{ issues.join(' ') }}</span>
        </span>
        <span v-else class="flex items-center gap-1 text-sm text-muted">
          <UIcon name="i-lucide-check" class="size-4 shrink-0" />
          {{ t('automations.template.expanded.ok') }}
        </span>
        <span class="flex-1" />
        <template v-if="confirming">
          <span class="text-sm text-highlighted">{{ t('automations.template.expanded.discardTitle') }}</span>
          <UButton :label="t('automations.template.expanded.keepEditing')" color="neutral" variant="outline" data-testid="template-keep" @click="confirming = false" />
          <UButton :label="t('automations.template.expanded.discard')" color="error" data-testid="template-discard" @click="discard" />
        </template>
        <template v-else>
          <UButton :label="t('automations.template.expanded.cancel')" color="neutral" variant="outline" data-testid="template-cancel" @click="requestClose" />
          <UButton :label="t('automations.template.expanded.apply')" data-testid="template-apply" @click="apply" />
        </template>
      </div>
    </template>
  </UModal>
</template>
