<template>
	<div ref="host" class="code-editor" :data-language="language" />
</template>

<script setup lang="ts">
import { defaultKeymap, history, historyKeymap, indentWithTab } from '@codemirror/commands'
import { HighlightStyle, StreamLanguage, syntaxHighlighting } from '@codemirror/language'
import { Compartment, EditorState } from '@codemirror/state'
import { EditorView, keymap, lineNumbers, placeholder as placeholderText } from '@codemirror/view'
import { tags } from '@lezer/highlight'
import { loadCodeMode } from '~/editor/codeModes'

const props = defineProps<{ language: string, label: string, placeholder?: string, autofocus?: boolean }>()
const model = defineModel<string>({ required: true })

const host = ref<HTMLElement>()
let view: EditorView | null = null
const syntax = new Compartment()
const wrapping = new Compartment()
const content = new Compartment()

const color = (name: string) => `var(--t-code-${name})`
const highlight = HighlightStyle.define([
	{ tag: [tags.comment, tags.quote, tags.meta], color: color('comment') },
	{ tag: [tags.keyword, tags.modifier, tags.operatorKeyword, tags.controlKeyword, tags.definitionKeyword, tags.moduleKeyword], color: color('keyword') },
	{ tag: [tags.string, tags.special(tags.string), tags.regexp, tags.monospace], color: color('string') },
	{ tag: [tags.number, tags.bool, tags.atom, tags.null], color: color('number') },
	{ tag: [tags.function(tags.variableName), tags.function(tags.propertyName), tags.definition(tags.variableName), tags.standard(tags.variableName), tags.typeName, tags.className], color: color('function') },
	{ tag: [tags.propertyName, tags.attributeName], color: color('key') },
	{ tag: [tags.special(tags.variableName), tags.self], color: color('variable') },
	{ tag: tags.tagName, color: color('tag') },
	{ tag: tags.heading, color: 'var(--ui-text-highlighted)', fontWeight: '600' },
	{ tag: tags.strong, fontWeight: '600' },
	{ tag: tags.emphasis, fontStyle: 'italic' },
	{ tag: tags.link, color: color('key'), textDecoration: 'underline' },
	{ tag: tags.inserted, color: color('inserted'), backgroundColor: color('inserted-bg') },
	{ tag: tags.deleted, color: color('deleted'), backgroundColor: color('deleted-bg') },
])

const theme = EditorView.theme({
	'&': { minHeight: '20rem', maxHeight: '60vh', fontSize: 'var(--text-code)', backgroundColor: 'var(--ui-bg)', color: 'var(--ui-text-highlighted)', border: '1px solid var(--ui-border-accented)', borderRadius: 'var(--ui-radius)' },
	'&.cm-focused': { outline: '2px solid var(--ui-primary)', outlineOffset: '-1px' },
	'.cm-scroller': { fontFamily: 'var(--font-mono)', lineHeight: '1.6', overflow: 'auto' },
	'.cm-content': { padding: '0.5rem 0', caretColor: 'var(--ui-text-highlighted)', fontVariantLigatures: 'none' },
	'.cm-gutters': { backgroundColor: 'var(--ui-bg)', color: 'var(--ui-text-dimmed)', border: 'none', borderTopLeftRadius: 'var(--ui-radius)', borderBottomLeftRadius: 'var(--ui-radius)' },
	'.cm-lineNumbers .cm-gutterElement': { padding: '0 0.5rem 0 0.75rem' },
	'.cm-placeholder': { color: 'var(--ui-text-dimmed)' },
	'&.cm-focused .cm-selectionBackground, .cm-selectionBackground, ::selection': { backgroundColor: 'color-mix(in oklab, var(--ui-primary) 25%, transparent)' },
	'.cm-cursor': { borderLeftColor: 'var(--ui-text-highlighted)' },
})

const prose = (language: string) => language === 'text' || language === 'markdown'

function contentAttributes(language: string) {
	return EditorView.contentAttributes.of({
		'aria-label': props.label,
		'aria-multiline': 'true',
		'spellcheck': prose(language) ? 'true' : 'false',
		'autocapitalize': 'off',
		'autocorrect': 'off',
		'data-testid': 'paste-content',
	})
}

let requested = 0
async function applyLanguage(language: string) {
	const ticket = ++requested
	const mode = await loadCodeMode(language)
	if (!view || ticket !== requested) return
	view.dispatch({
		effects: [
			syntax.reconfigure(mode ? StreamLanguage.define(mode) : []),
			wrapping.reconfigure(prose(language) ? EditorView.lineWrapping : []),
			content.reconfigure(contentAttributes(language)),
		],
	})
}

onMounted(() => {
	view = new EditorView({
		parent: host.value!,
		state: EditorState.create({
			doc: model.value,
			extensions: [
				lineNumbers(),
				history(),
				keymap.of([...defaultKeymap, ...historyKeymap, indentWithTab]),
				EditorState.tabSize.of(4),
				placeholderText(props.placeholder ?? ''),
				syntaxHighlighting(highlight),
				theme,
				syntax.of([]),
				wrapping.of(prose(props.language) ? EditorView.lineWrapping : []),
				content.of(contentAttributes(props.language)),
				EditorView.updateListener.of((update) => {
					if (update.docChanged) model.value = update.state.doc.toString()
				}),
			],
		}),
	})
	void applyLanguage(props.language)
	if (props.autofocus) view.focus()
})

watch(() => props.language, language => void applyLanguage(language))

watch(model, (value) => {
	if (!view || value === view.state.doc.toString()) return
	view.dispatch({ changes: { from: 0, to: view.state.doc.length, insert: value } })
})

onBeforeUnmount(() => {
	view?.destroy()
	view = null
})
</script>
