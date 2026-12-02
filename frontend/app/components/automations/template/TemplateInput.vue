<script setup lang="ts">
import { formFieldInjectionKey } from '@nuxt/ui/composables/useFormField'
import type { Editor, JSONContent } from '@tiptap/core'
import type { EditorSuggestionMenuItem, EditorToolbarItem } from '@nuxt/ui'
import { Extension } from '@tiptap/core'
import { Slice } from '@tiptap/pm/model'
import type { ResolvedPos } from '@tiptap/pm/model'
import type { EditorView } from '@tiptap/pm/view'
import type { StarterKitOptions } from '@tiptap/starter-kit'
import { MergeField } from '~/editor/mergeField'
import { docToMarkdown, markdownToDoc } from '~/editor/markdown'

const props = withDefaults(defineProps<{
  choices: ValueChoice[]
  sourceLabel: (source: string) => string
  sourceIcon?: (source: string) => string | undefined
  id?: string
  label?: string
  placeholder?: string
  multiline?: boolean
  disabled?: boolean
  describedby?: string
  invalid?: boolean
  format?: TextFormat
  tokens?: boolean
  variant?: 'inline' | 'expanded'
  preview?: boolean
}>(), { format: 'plain', tokens: true, variant: 'inline' })
const model = defineModel<string>({ default: '' })
const { t } = useI18n()

provide(formFieldInjectionKey, undefined)

const markdown = props.format === 'markdown'
const expanded = props.variant === 'expanded'
const multiline = computed(() => props.multiline || markdown || expanded)

const toDoc = (text: string) => (markdown ? markdownToDoc(text, props.tokens) : plainToDoc(text, props.tokens)) as JSONContent
const fromDoc = (doc: DocNode) => markdown ? docToMarkdown(doc) : docToPlain(doc)

const tokenInfo = useTemplateTokens(() => props.choices, props.sourceLabel, props.sourceIcon)
const expressions = ref<string[]>([])
const ambiguous = computed(() => tokenInfo.ambiguousLabels(expressions.value))
const openAt = ref<number | null>(null)
const insertOpen = ref(false)
const root = ref<{ editor?: Editor } | null>(null)
const editor = computed(() => root.value?.editor)

provide(templateEditorKey, {
  info: expression => tokenInfo.describe(expression, ambiguous.value),
  choices: () => props.choices,
  sourceLabel: props.sourceLabel,
  readonly: () => !!props.disabled,
  openAt,
  focus: () => editor.value?.commands.focus(),
})

let current = model.value ?? ''
const initial = toDoc(current)

function collect(doc: Editor['state']['doc']) {
  const list: string[] = []
  doc.descendants((node) => {
    if (node.type.name === 'mergeField') list.push(String(node.attrs.expression))
  })
  if (list.join('\u0000') !== expressions.value.join('\u0000')) expressions.value = list
}

function onUpdate() {
  const ed = editor.value
  if (!ed) return
  collect(ed.state.doc)
  const text = fromDoc(ed.state.doc.toJSON() as DocNode)
  if (text === current) return
  current = text
  model.value = text
}

watch(() => model.value ?? '', (value) => {
  const ed = editor.value
  if (!ed || value === current) return
  current = value
  const { from } = ed.state.selection
  ed.chain().setMeta('addToHistory', false).setContent(toDoc(value), { emitUpdate: false }).run()
  ed.commands.setTextSelection(Math.min(from, ed.state.doc.content.size))
  collect(ed.state.doc)
})

watch(() => props.disabled, value => editor.value?.setEditable(!value))
watch(editor, (ed) => {
  if (ed) collect(ed.state.doc)
})

function sliceText(slice: Slice) {
  const json = slice.content.toJSON() as DocNode[] | null
  if (!json?.length) return ''
  const inline = !json.some(n => ['paragraph', 'heading', 'blockquote', 'bulletList', 'orderedList', 'codeBlock', 'horizontalRule', 'listItem'].includes(n.type))
  return fromDoc({ type: 'doc', content: inline ? [{ type: 'paragraph', content: json }] : json })
}

function parseText(text: string, _context: ResolvedPos, _plain: boolean, view: EditorView) {
  const value = multiline.value ? text.replace(/\r\n?/g, '\n') : text.replace(/\r?\n/g, ' ')
  const doc = view.state.schema.nodeFromJSON(toDoc(value))
  return Slice.maxOpen(doc.content)
}

const SingleLine = Extension.create({
  name: 'singleLine',
  addKeyboardShortcuts() {
    const block = () => true
    return { 'Enter': block, 'Shift-Enter': block, 'Mod-Enter': block }
  },
})

const starterKit: Partial<StarterKitOptions> | false = markdown
  ? { underline: false, trailingNode: false, link: { openOnClick: false, autolink: false, linkOnPaste: true, isAllowedUri: (url: string) => safeHref(url) } }
  : false

const extensions = [
  ...(props.tokens ? [MergeField.configure({ onOpen: (pos) => { openAt.value = pos } })] : []),
  ...(multiline.value ? [] : [SingleLine]),
]

const editorProps = {
  clipboardTextSerializer: sliceText,
  clipboardTextParser: parseText,
}

const handlers = {
  mergeField: {
    canExecute: () => true,
    execute: (ed: Editor, item: { path: string }) => ed.chain().focus().insertMergeField(expressionFor(item.path)),
    isActive: () => false,
    isDisabled: undefined,
  },
}

const suggestions = computed<EditorSuggestionMenuItem[]>(() => {
  const groups = new Map<string, EditorSuggestionMenuItem[]>()
  const visit = (choice: ValueChoice) => {
    const info = tokenInfo.describe(expressionFor(choice.path))
    const key = choice.source
    if (!groups.has(key)) groups.set(key, [{ type: 'label', label: choice.source === 'subject' ? t('automations.values.currentFile') : props.sourceLabel(choice.source) }])
    groups.get(key)!.push({ kind: 'mergeField', path: choice.path, label: info.label, description: info.type ? t(`automations.values.types.${info.type}`) : undefined, icon: info.icon } as EditorSuggestionMenuItem)
    choice.children?.forEach(visit)
  }
  props.choices.forEach(visit)
  return [...groups.values()].flat()
})

const tip = (key: string) => ({ tooltip: { text: t(`automations.template.format.${key}`) }, label: undefined, 'aria-label': t(`automations.template.format.${key}`) })

const markItems: EditorToolbarItem[] = [
  { kind: 'mark', mark: 'bold', icon: 'i-lucide-bold', ...tip('bold') },
  { kind: 'mark', mark: 'italic', icon: 'i-lucide-italic', ...tip('italic') },
  { kind: 'mark', mark: 'strike', icon: 'i-lucide-strikethrough', ...tip('strike') },
  { kind: 'mark', mark: 'code', icon: 'i-lucide-code', ...tip('code') },
  { slot: 'link' as const, icon: 'i-lucide-link' },
] as EditorToolbarItem[]

const historyItems = [
  { kind: 'undo', icon: 'i-lucide-undo-2', ...tip('undo') },
  { kind: 'redo', icon: 'i-lucide-redo-2', ...tip('redo') },
] as EditorToolbarItem[]

const fixedItems = computed<EditorToolbarItem[][]>(() => markdown
  ? [
      [{
        icon: 'i-lucide-heading',
        ...tip('style'),
        content: { align: 'start' },
        items: [
          { kind: 'paragraph', label: t('automations.template.format.paragraph'), icon: 'i-lucide-pilcrow' },
          { kind: 'heading', level: 1, label: t('automations.template.format.heading', { level: 1 }), icon: 'i-lucide-heading-1' },
          { kind: 'heading', level: 2, label: t('automations.template.format.heading', { level: 2 }), icon: 'i-lucide-heading-2' },
          { kind: 'heading', level: 3, label: t('automations.template.format.heading', { level: 3 }), icon: 'i-lucide-heading-3' },
        ],
      }] as EditorToolbarItem[],
      markItems,
      [
        { kind: 'bulletList', icon: 'i-lucide-list', ...tip('bulletList') },
        { kind: 'orderedList', icon: 'i-lucide-list-ordered', ...tip('orderedList') },
        { kind: 'blockquote', icon: 'i-lucide-text-quote', ...tip('quote') },
        { kind: 'codeBlock', icon: 'i-lucide-square-code', ...tip('codeBlock') },
      ] as EditorToolbarItem[],
      historyItems,
    ]
  : [historyItems])

function insert(path: string) {
  const ed = editor.value
  insertOpen.value = false
  if (!ed) return
  const { from, to } = ed.state.selection
  ed.chain().focus().insertMergeField(expressionFor(path), { from, to }).run()
}

const attrs = Object.fromEntries(Object.entries(props.preview
  ? { 'role': 'document', 'aria-label': props.label, 'data-testid': 'template-rendered' }
  : {
      'id': props.id,
      'role': 'textbox',
      'aria-label': props.label,
      'aria-multiline': multiline.value ? 'true' : 'false',
      'aria-describedby': props.describedby,
      'aria-disabled': props.disabled ? 'true' : undefined,
      'spellcheck': markdown && !props.tokens ? 'true' : 'false',
      'data-testid': 'value-template-visual',
      'data-format': props.format,
    }).filter(([, v]) => v !== undefined))

function isolate(e: KeyboardEvent) {
  if (e.key !== 'Escape') e.stopPropagation()
}

const baseClass = [
  'sm:px-2.5 px-2.5 py-1.5 text-sm text-highlighted wrap-break-word',
  markdown ? '*:my-2 [&_p]:leading-6 [&_h1]:text-xl [&_h2]:text-lg [&_h3]:text-base [&_li]:my-0.5 [&_li>p]:my-0 [&_code]:text-xs [&_code]:py-0 [&_pre]:text-xs/5 [&_pre]:px-3 [&_pre]:py-2 [&_blockquote]:not-italic [&_blockquote]:text-muted [&_[data-type=horizontalRule]]:my-3' : '*:my-0 [&_p]:leading-6',
  props.format === 'json' ? 'font-mono text-xs [&_p]:whitespace-pre-wrap' : '',
  expanded ? 'min-h-full' : multiline.value ? 'min-h-28' : 'min-h-8 [&_p]:whitespace-pre',
].join(' ')

defineExpose({ insert, focus: () => editor.value?.commands.focus(), editor })
</script>

<template>
  <div
    class="template-input flex rounded-md bg-default ring ring-inset transition-shadow focus-within:ring-2"
    :class="[
      invalid ? 'ring-error focus-within:ring-error' : 'ring-control focus-within:ring-primary',
      disabled ? 'opacity-75 cursor-not-allowed' : '',
      multiline ? 'flex-col' : 'items-start',
      expanded ? 'h-full min-h-0' : '',
    ]"
    data-testid="template-editor"
    @keydown="isolate"
  >
    <UEditor
      ref="root"
      v-slot="{ editor: ed }"
      :model-value="initial"
      content-type="json"
      :starter-kit="starterKit"
      :image="false"
      :mention="false"
      :extensions="extensions"
      :handlers="handlers"
      :editor-props="editorProps"
      :editable="!disabled"
      :placeholder="placeholder ? { placeholder, mode: 'firstLine' } : undefined"
      v-bind="attrs"
      :ui="{
        root: expanded ? 'min-w-0 flex-1 min-h-0 flex flex-col' : 'min-w-0 flex-1',
        content: expanded ? 'flex-1 min-h-0 overflow-y-auto' : multiline ? 'max-h-80 overflow-y-auto' : 'overflow-x-auto',
        base: baseClass,
      }"
      @update:model-value="onUpdate"
    >
      <div v-if="expanded && !disabled" class="flex items-center gap-1 border-b border-default p-1 overflow-x-auto" data-testid="template-toolbar">
        <UEditorToolbar :editor="ed" :items="fixedItems" size="xs" layout="fixed">
          <template #link>
            <AutomationsTemplateLink :editor="ed" :choices="choices" :source-label="sourceLabel" :tokens="tokens" />
          </template>
        </UEditorToolbar>
        <span class="flex-1" />
        <slot name="toolbar-end" />
      </div>
      <UEditorToolbar
        v-if="markdown && !expanded && !disabled"
        :editor="ed"
        :items="[markItems]"
        size="xs"
        layout="bubble"
        plugin-key="templateBubble"
        data-testid="template-bubble"
      >
        <template #link>
          <AutomationsTemplateLink :editor="ed" :choices="choices" :source-label="sourceLabel" :tokens="tokens" />
        </template>
      </UEditorToolbar>
      <UEditorSuggestionMenu
        v-if="tokens && !disabled"
        :editor="ed"
        :items="suggestions"
        char="{{"
        plugin-key="mergeFieldMenu"
        :filter-fields="['label', 'description', 'path']"
        :limit="60"
        :suggestion="{ allowedPrefixes: null }"
      />
    </UEditor>
    <div v-if="!disabled && !expanded && (tokens || $slots.toolbar)" class="flex items-center gap-1 p-1" :class="multiline ? 'border-t border-default' : 'shrink-0'">
      <UPopover v-if="tokens" v-model:open="insertOpen" :content="{ align: multiline ? 'start' : 'end' }">
        <UTooltip :text="t('automations.values.insert')" :disabled="multiline">
          <UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-plus" :label="multiline ? t('automations.values.insert') : undefined" :aria-label="t('automations.values.insert')" data-testid="template-insert" @mousedown.prevent />
        </UTooltip>
        <template #content>
          <div @keydown="isolate">
            <AutomationsValueTree :choices="choices" want="any" :source-label="sourceLabel" @pick="insert" />
          </div>
        </template>
      </UPopover>
      <slot name="toolbar" />
    </div>
  </div>
</template>

