<script setup lang="ts">
import type { Editor, JSONContent } from '@tiptap/core'
import type { EditorSuggestionMenuItem } from '@nuxt/ui'
import { Extension } from '@tiptap/core'
import { Fragment, Slice } from '@tiptap/pm/model'
import type { ResolvedPos } from '@tiptap/pm/model'
import type { EditorView } from '@tiptap/pm/view'
import { MergeField } from '~/editor/mergeField'

const props = defineProps<{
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
}>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()

const tokens = useTemplateTokens(() => props.choices, props.sourceLabel, props.sourceIcon)
const expressions = ref<string[]>([])
const ambiguous = computed(() => tokens.ambiguousLabels(expressions.value))
const openAt = ref<number | null>(null)
const insertOpen = ref(false)
const root = ref<{ editor?: Editor } | null>(null)
const editor = computed(() => root.value?.editor)

provide(templateEditorKey, {
  info: expression => tokens.describe(expression, ambiguous.value),
  choices: () => props.choices,
  sourceLabel: props.sourceLabel,
  readonly: () => !!props.disabled,
  openAt,
  focus: () => editor.value?.commands.focus(),
})

let current = model.value ?? ''
const initial = plainToDoc(current) as JSONContent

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
  const text = docToPlain(ed.state.doc.toJSON() as DocNode)
  if (text === current) return
  current = text
  model.value = text
}

watch(() => model.value ?? '', (value) => {
  const ed = editor.value
  if (!ed || value === current) return
  current = value
  const { from } = ed.state.selection
  ed.chain().setMeta('addToHistory', false).setContent(plainToDoc(value) as JSONContent, { emitUpdate: false }).run()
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
  const block = json.some(n => n.type === 'paragraph')
  return block ? docToPlain({ type: 'doc', content: json }) : docToPlain({ type: 'doc', content: [{ type: 'paragraph', content: json }] })
}

function parseText(text: string, _context: ResolvedPos, _plain: boolean, view: EditorView) {
  const value = props.multiline ? text.replace(/\r\n?/g, '\n') : text.replace(/\r?\n/g, ' ')
  const doc = view.state.schema.nodeFromJSON(plainToDoc(value))
  return new Slice(Fragment.from(doc.content), 1, 1)
}

const SingleLine = Extension.create({
  name: 'singleLine',
  addKeyboardShortcuts() {
    const block = () => true
    return { 'Enter': block, 'Shift-Enter': block, 'Mod-Enter': block }
  },
})

const extensions = computed(() => [
  MergeField.configure({ onOpen: (pos) => { openAt.value = pos } }),
  ...(props.multiline ? [] : [SingleLine]),
])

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
    const info = tokens.describe(expressionFor(choice.path))
    const key = choice.source
    if (!groups.has(key)) groups.set(key, [{ type: 'label', label: choice.source === 'subject' ? t('automations.values.currentFile') : props.sourceLabel(choice.source) }])
    groups.get(key)!.push({ kind: 'mergeField', path: choice.path, label: info.label, description: info.type ? t(`automations.values.types.${info.type}`) : undefined, icon: info.icon } as EditorSuggestionMenuItem)
    choice.children?.forEach(visit)
  }
  props.choices.forEach(visit)
  return [...groups.values()].flat()
})

function insert(path: string) {
  const ed = editor.value
  insertOpen.value = false
  if (!ed) return
  const { from, to } = ed.state.selection
  ed.chain().focus().insertMergeField(expressionFor(path), { from, to }).run()
}

const attrs = Object.fromEntries(Object.entries({
  'id': props.id,
  'role': 'textbox',
  'aria-label': props.label,
  'aria-multiline': props.multiline ? 'true' : 'false',
  'aria-describedby': props.describedby,
  'aria-disabled': props.disabled ? 'true' : undefined,
  'spellcheck': 'false',
  'data-testid': 'value-template-visual',
}).filter(([, v]) => v !== undefined))

function isolate(e: KeyboardEvent) {
  if (e.key !== 'Escape') e.stopPropagation()
}

defineExpose({ insert, focus: () => editor.value?.commands.focus(), editor })
</script>

<template>
  <div
    class="template-input flex rounded-md bg-default ring ring-inset transition-shadow focus-within:ring-2"
    :class="[invalid ? 'ring-error focus-within:ring-error' : 'ring-control focus-within:ring-primary', disabled ? 'opacity-75 cursor-not-allowed' : '', multiline ? 'flex-col' : 'items-start']"
    data-testid="template-editor"
    @keydown="isolate"
  >
    <UEditor
      ref="root"
      v-slot="{ editor: ed }"
      :model-value="initial"
      content-type="json"
      :starter-kit="false"
      :image="false"
      :mention="false"
      :extensions="extensions"
      :handlers="handlers"
      :editor-props="editorProps"
      :editable="!disabled"
      :placeholder="placeholder ? { placeholder, mode: 'firstLine' } : undefined"
      v-bind="attrs"
      :ui="{
        root: 'min-w-0 flex-1',
        content: multiline ? 'max-h-80 overflow-y-auto' : 'overflow-x-auto',
        base: [
          'sm:px-2.5 px-2.5 py-1.5 text-sm text-highlighted *:my-0 [&_p]:leading-6 wrap-break-word',
          multiline ? 'min-h-28' : 'min-h-8 [&_p]:whitespace-pre',
        ].join(' '),
      }"
      @update:model-value="onUpdate"
    >
      <UEditorSuggestionMenu
        v-if="!disabled"
        :editor="ed"
        :items="suggestions"
        char="{{"
        plugin-key="mergeFieldMenu"
        :filter-fields="['label', 'description', 'path']"
        :limit="60"
        :suggestion="{ allowedPrefixes: null }"
      />
    </UEditor>
    <div v-if="!disabled" class="flex items-center gap-1 p-1" :class="multiline ? 'border-t border-default' : 'shrink-0'">
      <UPopover v-model:open="insertOpen" :content="{ align: multiline ? 'start' : 'end' }">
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
