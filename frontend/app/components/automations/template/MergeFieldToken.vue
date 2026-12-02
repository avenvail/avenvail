<script setup lang="ts">
import { NodeViewWrapper, nodeViewProps } from '@tiptap/vue-3'

const props = defineProps(nodeViewProps)
const ctx = inject(templateEditorKey)!
const { t } = useI18n()
const toast = useToast()

const expression = computed(() => String(props.node.attrs.expression ?? ''))
const info = computed(() => ctx.info(expression.value))
const open = ref(false)
const replacing = ref(false)
const readonly = computed(() => ctx.readonly() || !props.editor.isEditable)

const filterText = computed(() => info.value.filters.map(f => f.args.length ? `${f.name}: ${f.args.map(a => `'${a}'`).join(', ')}` : f.name).join(' · '))
const problem = computed(() => {
  if (info.value.state === 'invalid') return t(parseExpression(expression.value).error === 'filter' ? 'automations.template.invalidFilter' : 'automations.template.invalid')
  if (info.value.state === 'missing') return t('automations.template.missing')
  if (info.value.state === 'maybe') return t('automations.values.mayBeMissingHelp')
  return ''
})

watch(() => ctx.openAt.value, (pos) => {
  if (pos !== null && pos === props.getPos()) {
    ctx.openAt.value = null
    open.value = true
  }
})

watch(open, (value) => {
  if (!value) replacing.value = false
})

function range() {
  const pos = props.getPos()
  return typeof pos === 'number' ? { from: pos, to: pos + toRaw(props.node).nodeSize } : null
}

function remove() {
  const r = range()
  open.value = false
  if (!r) return
  props.editor.chain().focus().deleteRange(r).run()
}

function replace(path: string) {
  const r = range()
  open.value = false
  if (!r) return
  props.editor.chain().focus().insertMergeField(replacePath(expression.value, path), r).run()
}

async function copy() {
  try {
    await navigator.clipboard.writeText(expression.value)
    toast.add({ title: t('automations.template.copied'), color: 'success', icon: 'i-lucide-clipboard-check' })
  }
  catch {
    toast.add({ title: t('fileDetail.copyError'), description: expression.value, color: 'warning', icon: 'i-lucide-clipboard-x' })
  }
  open.value = false
}

function closed(e: Event) {
  e.preventDefault()
  if (props.editor.isFocused) return
  const r = range()
  if (r) props.editor.chain().focus().setTextSelection(r.to).run()
  else ctx.focus()
}

function isolate(e: KeyboardEvent) {
  if (e.key !== 'Escape') e.stopPropagation()
}
</script>

<template>
  <NodeViewWrapper
    as="span"
    class="merge-field group/token relative inline align-baseline mx-px"
    :data-state="info.state"
    :data-expression="expression"
    data-testid="merge-field"
  >
    <UPopover v-model:open="open" :content="{ align: 'start', side: 'bottom', sideOffset: 4, onCloseAutoFocus: closed }">
      <span
        role="button"
        tabindex="-1"
        :aria-label="t('automations.template.token', { value: info.label })"
        class="inline-flex items-center gap-1 max-w-full rounded-sm px-1 text-[0.9em] leading-[1.45] font-medium ring ring-inset cursor-pointer select-none transition-colors"
        :class="[
          info.state === 'invalid' || info.state === 'missing' ? 'bg-error/10 text-error ring-error/30'
          : info.state === 'maybe' ? 'bg-warning/10 text-highlighted ring-warning/40'
            : 'bg-primary/10 text-highlighted ring-primary/20 hover:bg-primary/15',
          selected ? 'ring-2 ring-primary' : '',
        ]"
        :title="expression"
        data-testid="merge-field-label"
      >
        <UIcon :name="info.icon" class="size-3 shrink-0" :class="info.state === 'ok' ? 'text-primary' : info.state === 'maybe' ? 'text-warning' : ''" />
        <span class="truncate">{{ info.label }}</span>
        <span v-if="info.filters.length" class="text-muted font-normal">· {{ info.filters.map(f => f.name).join(' · ') }}</span>
      </span>
      <template #content>
        <div class="w-80 max-w-[calc(100vw-2rem)]" data-testid="merge-field-popover" @keydown="isolate">
          <AutomationsValueTree v-if="replacing" :choices="ctx.choices()" want="any" :source-label="ctx.sourceLabel" @pick="replace" />
          <template v-else>
            <div class="p-3 space-y-2">
              <p class="flex items-center gap-1.5 text-sm font-medium text-highlighted">
                <UIcon :name="info.icon" class="size-4 shrink-0 text-muted" />
                <span class="truncate">{{ info.label }}</span>
              </p>
              <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-meta">
                <template v-if="info.sourceName">
                  <dt class="text-muted">
                    {{ t('automations.template.source') }}
                  </dt>
                  <dd class="text-default truncate">
                    {{ info.trail }}
                  </dd>
                </template>
                <template v-if="info.type">
                  <dt class="text-muted">
                    {{ t('automations.template.type') }}
                  </dt>
                  <dd class="text-default">
                    {{ t(`automations.values.types.${info.type}`) }}
                  </dd>
                </template>
                <template v-if="filterText">
                  <dt class="text-muted">
                    {{ t('automations.template.filters') }}
                  </dt>
                  <dd class="text-default font-mono text-xs break-all">
                    {{ filterText }}
                  </dd>
                </template>
              </dl>
              <p v-if="info.description" class="text-meta text-muted">
                {{ info.description }}
              </p>
              <code class="block rounded-md bg-muted px-2 py-1 font-mono text-xs text-default break-all" data-testid="merge-field-expression">{{ expression }}</code>
              <p v-if="problem" class="flex items-start gap-1 text-meta" :class="info.state === 'maybe' ? 'text-warning' : 'text-error'">
                <UIcon name="i-lucide-triangle-alert" class="size-3.5 shrink-0 mt-0.5" />
                <span>{{ problem }}</span>
              </p>
            </div>
            <div class="border-t border-default p-1 flex flex-col">
              <UButton v-if="!readonly" color="neutral" variant="ghost" size="sm" icon="i-lucide-replace" :label="t('automations.template.replace')" class="justify-start" data-testid="merge-field-replace" @click="replacing = true" />
              <UButton color="neutral" variant="ghost" size="sm" icon="i-lucide-copy" :label="t('automations.template.copy')" class="justify-start" data-testid="merge-field-copy" @click="copy" />
              <UButton v-if="!readonly" color="error" variant="ghost" size="sm" icon="i-lucide-x" :label="t('automations.template.remove')" class="justify-start" data-testid="merge-field-remove" @click="remove" />
            </div>
          </template>
        </div>
      </template>
    </UPopover>
    <button
      v-if="!readonly"
      type="button"
      tabindex="-1"
      :aria-label="t('automations.template.removeNamed', { value: info.label })"
      class="absolute -top-1.5 -end-1.5 size-3.5 items-center justify-center rounded-full bg-inverted text-inverted"
      :class="selected ? 'inline-flex' : 'hidden group-hover/token:inline-flex'"
      data-testid="merge-field-x"
      @mousedown.prevent
      @click.stop="remove"
    >
      <UIcon name="i-lucide-x" class="size-2.5" />
    </button>
  </NodeViewWrapper>
</template>
