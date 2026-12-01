<script setup lang="ts">
const props = defineProps<{
  choices: ValueChoice[]
  sourceLabel: (source: string) => string
  id?: string
  placeholder?: string
  multiline?: boolean
  disabled?: boolean
  raw?: boolean
  maxlength?: number
  describedby?: string
  label?: string
}>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()
const { refLabel } = useStepSummary()

const editor = ref<HTMLElement | null>(null)
const insertOpen = ref(false)
let rendered: string | null = null
let saved: Range | null = null
let braces = false

function tokenLabel(path: string, filters: string[]) {
  const choice = findChoice(props.choices, path)
  const base = refLabel(path, props.sourceLabel) || path
  return { text: filters.length ? `${base} · ${filters.join(' · ')}` : base, missing: !choice }
}

function token(expr: string, path: string, filters: string[]) {
  const span = document.createElement('span')
  const label = tokenLabel(path, filters)
  span.contentEditable = 'false'
  span.dataset.expr = expr
  span.title = expr
  span.textContent = label.text
  span.setAttribute('role', 'img')
  span.setAttribute('aria-label', t('automations.template.token', { value: label.text }))
  span.className = `inline-flex items-center rounded px-1 mx-px text-xs leading-5 font-medium align-baseline ring ring-inset ${label.missing ? 'bg-warning/10 text-warning ring-warning/30' : 'bg-elevated text-highlighted ring-accented'}`
  return span
}

function render(text: string) {
  const root = editor.value
  if (!root) return
  root.replaceChildren()
  for (const part of templateParts(text)) {
    if ('expr' in part) root.append(token(part.expr, part.path, part.filters))
    else root.append(document.createTextNode(part.text))
  }
  if (text.endsWith('\n')) root.append(tail())
  rendered = text
}

function tail() {
  const br = document.createElement('br')
  br.dataset.tail = ''
  return br
}

function serialize(node: Node): string {
  let out = ''
  node.childNodes.forEach((child) => {
    if (child.nodeType === Node.TEXT_NODE) out += child.textContent ?? ''
    else if (child instanceof HTMLElement) {
      if (child.dataset.expr !== undefined) out += child.dataset.expr
      else if (child.tagName === 'BR') out += child.dataset.tail !== undefined ? '' : '\n'
      else {
        if (out && !out.endsWith('\n') && (child.tagName === 'DIV' || child.tagName === 'P')) out += '\n'
        out += serialize(child)
      }
    }
  })
  return out.replace(/​/g, '')
}

function onInput() {
  const root = editor.value
  if (!root) return
  const text = serialize(root)
  rendered = text
  model.value = text
  if (text.endsWith('\n') && !(root.lastChild instanceof HTMLElement && root.lastChild.dataset.tail !== undefined)) root.append(tail())
  const before = textBeforeCaret()
  if (before.endsWith('{{')) {
    braces = true
    remember()
    insertOpen.value = true
  }
}

function textBeforeCaret() {
  const selection = window.getSelection()
  if (!selection?.rangeCount || !editor.value) return ''
  const range = selection.getRangeAt(0)
  if (!editor.value.contains(range.startContainer)) return ''
  const node = range.startContainer
  return node.nodeType === Node.TEXT_NODE ? (node.textContent ?? '').slice(0, range.startOffset) : ''
}

function remember() {
  const selection = window.getSelection()
  if (selection?.rangeCount && editor.value?.contains(selection.getRangeAt(0).startContainer)) saved = selection.getRangeAt(0).cloneRange()
}

function onKeydown(e: KeyboardEvent) {
  if (e.key === 'Enter') {
    e.preventDefault()
    if (props.multiline) document.execCommand('insertText', false, '\n')
  }
}

function onPaste(e: ClipboardEvent) {
  e.preventDefault()
  const text = e.clipboardData?.getData('text/plain') ?? ''
  document.execCommand('insertText', false, props.multiline ? text : text.replace(/\r?\n/g, ' '))
}

function insert(path: string) {
  insertOpen.value = false
  const root = editor.value
  const expr = `{{ ${path} }}`
  if (!root) return
  let range = saved
  if (!range || !root.contains(range.startContainer)) {
    range = document.createRange()
    range.selectNodeContents(root)
    range.collapse(false)
  }
  if (braces && range.startContainer.nodeType === Node.TEXT_NODE && range.startOffset >= 2) {
    const text = range.startContainer.textContent ?? ''
    if (text.slice(range.startOffset - 2, range.startOffset) === '{{') {
      range.setStart(range.startContainer, range.startOffset - 2)
    }
  }
  braces = false
  range.deleteContents()
  const span = token(expr, path, [])
  range.insertNode(span)
  const after = document.createRange()
  after.setStartAfter(span)
  after.collapse(true)
  const selection = window.getSelection()
  selection?.removeAllRanges()
  selection?.addRange(after)
  saved = after.cloneRange()
  onInput()
  root.focus()
}

function onInsertOpen(open: boolean) {
  if (open) remember()
  else braces = false
}

watch(() => [model.value, props.raw] as const, ([value, raw], old) => {
  if (!raw && (value !== rendered || old?.[1])) nextTick(() => render(value ?? ''))
})

watch(() => props.choices, () => {
  if (!props.raw && document.activeElement !== editor.value) render(model.value ?? '')
})

onMounted(() => { if (!props.raw) render(model.value ?? '') })

const rawText = computed({
  get: () => model.value ?? '',
  set: (v: string) => { model.value = v },
})

defineExpose({ insert })
</script>

<template>
  <div class="space-y-1" data-testid="template-editor">
    <UTextarea
      v-if="raw"
      :id="id"
      v-model="rawText"
      :rows="multiline ? 3 : 1"
      autoresize
      :maxlength="maxlength"
      :placeholder="placeholder"
      :disabled="disabled"
      class="w-full"
      :ui="{ base: 'font-mono text-xs' }"
      :aria-describedby="describedby"
      data-testid="value-template"
    />
    <div
      v-else
      :id="id"
      ref="editor"
      role="textbox"
      :aria-label="label"
      :aria-multiline="multiline ? 'true' : 'false'"
      :aria-disabled="disabled ? 'true' : undefined"
      :aria-describedby="describedby"
      :aria-placeholder="placeholder"
      :data-placeholder="placeholder"
      :contenteditable="disabled ? 'false' : 'true'"
      spellcheck="false"
      class="template-input w-full rounded-md bg-default ring ring-inset ring-accented px-2.5 py-1.5 text-sm text-highlighted whitespace-pre-wrap break-words focus:outline-none focus-visible:ring-2 focus-visible:ring-primary"
      :class="[multiline ? 'min-h-16' : 'min-h-8', disabled ? 'opacity-75 cursor-not-allowed' : '']"
      data-testid="value-template-visual"
      @input="onInput"
      @keydown="onKeydown"
      @paste="onPaste"
      @keyup="remember"
      @mouseup="remember"
      @blur="remember"
    />
    <UPopover v-if="!disabled" v-model:open="insertOpen" :content="{ align: 'start' }" @update:open="onInsertOpen">
      <UButton size="xs" color="neutral" variant="link" icon="i-lucide-plus" :label="t('automations.values.insert')" class="px-0" data-testid="template-insert" />
      <template #content>
        <AutomationsValueTree :choices="choices" want="any" :source-label="sourceLabel" @pick="insert" />
      </template>
    </UPopover>
  </div>
</template>

<style scoped>
.template-input:empty::before {
  content: attr(data-placeholder);
  color: var(--ui-text-dimmed);
  pointer-events: none;
}
</style>
