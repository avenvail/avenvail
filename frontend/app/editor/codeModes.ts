import type { StreamParser } from '@codemirror/language'

type Loader = () => Promise<StreamParser<unknown>>

const phpWords = (list: string) => Object.fromEntries(list.split(' ').map(w => [w, true]))

/** Syntax modes for the paste editor, loaded on demand; keys match pasteLanguages values. */
const loaders: Record<string, Loader> = {
	markdown: async () => markdown,
	bash: () => import('@codemirror/legacy-modes/mode/shell').then(m => m.shell),
	c: () => import('@codemirror/legacy-modes/mode/clike').then(m => m.cpp),
	csharp: () => import('@codemirror/legacy-modes/mode/clike').then(m => m.csharp),
	css: () => import('@codemirror/legacy-modes/mode/css').then(m => m.sCSS),
	diff: () => import('@codemirror/legacy-modes/mode/diff').then(m => m.diff),
	dockerfile: () => import('@codemirror/legacy-modes/mode/dockerfile').then(m => m.dockerFile),
	go: () => import('@codemirror/legacy-modes/mode/go').then(m => m.go),
	html: () => import('@codemirror/legacy-modes/mode/xml').then(m => m.html),
	java: () => import('@codemirror/legacy-modes/mode/clike').then(m => m.java),
	javascript: () => import('@codemirror/legacy-modes/mode/javascript').then(m => m.javascript),
	json: () => import('@codemirror/legacy-modes/mode/javascript').then(m => m.json),
	lua: () => import('@codemirror/legacy-modes/mode/lua').then(m => m.lua),
	php: () => import('@codemirror/legacy-modes/mode/clike').then(m => m.clike({
		name: 'php',
		keywords: phpWords('abstract and array as break case catch class clone const continue declare default do echo else elseif empty enddeclare endfor endforeach endif endswitch endwhile enum extends final finally fn for foreach function global goto if implements include include_once instanceof insteadof interface isset list match namespace new or print private protected public readonly require require_once return static switch throw trait try unset use var while xor yield'),
		atoms: phpWords('true false null TRUE FALSE NULL'),
		hooks: {
			$: (stream: { eatWhile: (match: RegExp) => boolean }) => {
				stream.eatWhile(/\w/)
				return 'variable-2'
			},
		},
	})),
	powershell: () => import('@codemirror/legacy-modes/mode/powershell').then(m => m.powerShell),
	python: () => import('@codemirror/legacy-modes/mode/python').then(m => m.python),
	ruby: () => import('@codemirror/legacy-modes/mode/ruby').then(m => m.ruby),
	rust: () => import('@codemirror/legacy-modes/mode/rust').then(m => m.rust),
	sql: () => import('@codemirror/legacy-modes/mode/sql').then(m => m.standardSQL),
	swift: () => import('@codemirror/legacy-modes/mode/swift').then(m => m.swift),
	toml: () => import('@codemirror/legacy-modes/mode/toml').then(m => m.toml),
	typescript: () => import('@codemirror/legacy-modes/mode/javascript').then(m => m.typescript),
	yaml: () => import('@codemirror/legacy-modes/mode/yaml').then(m => m.yaml),
}

export function loadCodeMode(language: string): Promise<StreamParser<unknown>> | null {
	return loaders[language]?.() ?? null
}

export function hasCodeMode(language: string) {
	return language in loaders
}

interface MarkdownState { fence: string | null }

const headingPattern = /^#{1,6}(\s|$)/
const fencePattern = /^\s*(`{3,}|~{3,})/

/** A small Markdown mode: headings, quotes, fenced and inline code, emphasis and links. */
const markdown: StreamParser<MarkdownState> = {
	name: 'markdown',
	startState: () => ({ fence: null }),
	copyState: state => ({ ...state }),
	token(stream, state) {
		if (stream.sol()) {
			const fence = stream.match(fencePattern, false) as RegExpMatchArray | null
			if (fence) {
				const marker = fence[1]!
				if (state.fence === null) state.fence = marker[0]!.repeat(3)
				else if (marker.startsWith(state.fence)) state.fence = null
				stream.skipToEnd()
				return 'meta'
			}
			if (state.fence !== null) {
				stream.skipToEnd()
				return 'monospace'
			}
			if (stream.match(headingPattern)) {
				stream.skipToEnd()
				return 'heading'
			}
			if (stream.match(/^\s*>/)) {
				stream.skipToEnd()
				return 'quote'
			}
			if (stream.match(/^\s*([-*+]|\d+[.)])\s/)) return 'keyword'
		}
		if (state.fence !== null) {
			stream.skipToEnd()
			return 'monospace'
		}
		if (stream.match(/^`[^`]+`/)) return 'monospace'
		if (stream.match(/^\[[^\]\n]*\]\([^)\n]*\)/)) return 'link'
		if (stream.match(/^(\*\*|__)(?=\S)[^\n]*?\S\1/)) return 'strong'
		if (stream.match(/^([*_])(?=\S)[^\n*_]*?\S\1/)) return 'emphasis'
		stream.next()
		stream.eatWhile(/[^`[*_\n]/)
		return null
	},
}
