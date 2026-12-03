import { MarkdownManager } from '@tiptap/markdown'
import StarterKit from '@tiptap/starter-kit'
import { splitTemplate, type DocNode } from '../utils/template'

type Mark = NonNullable<DocNode['marks']>[number]

let manager: MarkdownManager | null = null

function markdown() {
  manager ??= new MarkdownManager({
    extensions: [StarterKit.configure({ undoRedo: false, underline: false, trailingNode: false, dropcursor: false, gapcursor: false, listKeymap: false })],
    markedOptions: { gfm: true },
  } as ConstructorParameters<typeof MarkdownManager>[0])
  return manager
}

function placeholderKey(text: string) {
  let key = 'AVENVAILMF'
  while (text.includes(key)) key += 'X'
  return key
}

/** Markdown template text as an editor document, with placeholders as merge fields wherever they appear. */
export function markdownToDoc(text: string, tokens = true): DocNode {
  const key = placeholderKey(text)
  const expressions: string[] = []
  const source = (tokens ? splitTemplate(text) : [{ text }]).map((s) => {
    if ('text' in s) return s.text
    expressions.push(s.expression)
    return `${key}${expressions.length - 1}Q`
  }).join('')
  const pattern = new RegExp(`${key}(\\d+)Q`, 'g')
  const restore = (value: string) => value.replace(pattern, (_, i: string) => expressions[Number(i)] ?? '')

  function inline(node: DocNode): DocNode[] {
    if (node.type !== 'text') return [node]
    const out: DocNode[] = []
    const marks = node.marks?.map(m => m.type === 'link' ? { ...m, attrs: { ...m.attrs, href: restore(String(m.attrs?.href ?? '')) } } : m)
    const withMarks = (n: DocNode) => (marks?.length ? { ...n, marks } : n)
    let last = 0
    const value = node.text ?? ''
    const push = (part: string) => {
      part.split('\n').forEach((line, i) => {
        if (i > 0) out.push({ type: 'hardBreak' })
        if (line) out.push(withMarks({ type: 'text', text: line }))
      })
    }
    for (const match of value.matchAll(pattern)) {
      push(value.slice(last, match.index))
      out.push(withMarks({ type: 'mergeField', attrs: { expression: expressions[Number(match[1])] ?? '' } }))
      last = match.index! + match[0].length
    }
    push(value.slice(last))
    return out
  }

  function walk(node: DocNode): DocNode {
    if (node.type === 'codeBlock') return { ...node, content: node.content?.map(c => ({ ...c, text: restore(c.text ?? '') })) }
    if (!node.content) return node
    const content = node.content.flatMap(c => c.type === 'text' || c.type === 'hardBreak' ? inline(c) : [walk(c)])
    return { ...node, content }
  }

  const doc = walk(markdown().parse(source) as DocNode)
  if (!doc.content?.length) doc.content = [{ type: 'paragraph' }]
  return doc
}

const markOrder = ['link', 'bold', 'italic', 'strike', 'code']
const markDelims: Record<string, string> = { bold: '**', italic: '*', strike: '~~' }

function escapeText(text: string, lineStart: boolean) {
  const parts = text.split(/(https?:\/\/[^\s<]+)/)
  if (parts.length > 1) return parts.map((part, i) => i % 2 ? part : escapePart(part, lineStart && i === 0)).join('')
  return escapePart(text, lineStart)
}

function escapePart(text: string, lineStart: boolean) {
  let out = text
    .replace(/\\(?=[!-/:-@[-`{-~])/g, '\\\\')
    .replace(/[`~]/g, '\\$&')
    .replace(/\*/g, (m, i: number, all: string) => /\s/.test(all[i - 1] ?? '') && /\s/.test(all[i + 1] ?? '') ? m : '\\*')
    .replace(/&(?=#?\w+;)/g, '\\&')
    .replace(/\](?=[([])/g, '\\]')
    .replace(/(^|[^A-Za-z0-9])_/g, m => m.replace('_', '\\_'))
  if (lineStart) {
    out = out
      .replace(/^(\s*)([#>+=])/, '$1\\$2')
      .replace(/^(\s*)-(?=\s|-*$)/, '$1\\-')
      .replace(/^(\s*\d+)([.)])(?=\s|$)/, '$1\\$2')
  }
  return out
}

function sortMarks(marks: Mark[] | undefined) {
  return [...(marks ?? [])].filter(m => markOrder.includes(m.type)).sort((a, b) => markOrder.indexOf(a.type) - markOrder.indexOf(b.type))
}

function sameMark(a: Mark, b: Mark) {
  return a.type === b.type && (a.type !== 'link' || a.attrs?.href === b.attrs?.href)
}

/** The last index of a run of nodes that is a bare URL linking to itself, written as plain text so it stays an autolink, or -1. */
function bareLink(nodes: DocNode[], start: number) {
  const link = (n: DocNode | undefined) => n?.marks?.length === 1 && n.marks[0]!.type === 'link' ? String(n.marks[0]!.attrs?.href ?? '') : null
  const href = link(nodes[start])
  if (href === null || nodes[start]!.type !== 'text' || (start > 0 && link(nodes[start - 1]) === href)) return -1
  let end = start
  let text = nodes[start]!.text ?? ''
  while (link(nodes[end + 1]) === href && (nodes[end + 1]!.type === 'text' || nodes[end + 1]!.type === 'mergeField')) {
    end++
    text += nodes[end]!.type === 'mergeField' ? String(nodes[end]!.attrs?.expression ?? '') : nodes[end]!.text ?? ''
  }
  return text === href && /^https?:\/\/\S+$/.test(text.replace(/\{\{[\s\S]*?\}\}/g, 'x')) ? end : -1
}

function inlineMarkdown(nodes: DocNode[] = []) {
  let out = ''
  const open: Mark[] = []
  let atLineStart = true

  const close = (mark: Mark) => {
    if (mark.type === 'link') {
      const href = String(mark.attrs?.href ?? '')
      out += `](${/[\s()]/.test(href.replace(/\{\{[\s\S]*?\}\}/g, 'x')) ? `<${href}>` : href})`
    }
    else out += mark.type === 'code' ? codePad + codeFence : markDelims[mark.type]
  }

  let codeFence = '`'
  let codePad = ''
  let pending = ''
  let skip = -1
  nodes.forEach((node, index) => {
    if (index <= skip) return
    const end = bareLink(nodes, index)
    if (end >= 0) {
      while (open.length) close(open.pop()!)
      out += pending + nodes.slice(index, end + 1).map(n => n.type === 'mergeField' ? String(n.attrs?.expression ?? '') : n.text ?? '').join('')
      pending = ''
      atLineStart = false
      skip = end
      return
    }
    const marks = sortMarks(node.marks)
    let keep = 0
    while (keep < open.length && keep < marks.length && sameMark(open[keep]!, marks[keep]!)) keep++
    let value = node.type === 'text' ? node.text ?? '' : ''
    let lead = ''
    if (node.type === 'text' && (open.length > keep || marks.length > keep)) {
      lead = /^\s*/.exec(value)![0]
      value = value.slice(lead.length)
    }
    while (open.length > keep) close(open.pop()!)
    out += pending + escapeText(lead, atLineStart)
    pending = ''
    for (const mark of marks.slice(keep)) {
      if (mark.type === 'code') {
        let run = ''
        for (let i = index; i < nodes.length && nodes[i]!.marks?.some(m => m.type === 'code'); i++) run += nodes[i]!.type === 'mergeField' ? String(nodes[i]!.attrs?.expression ?? '') : nodes[i]!.text ?? ''
        codeFence = '`'.repeat(Math.max(0, ...(run.match(/`+/g) ?? []).map(r => r.length)) + 1)
        codePad = run.includes('`') ? ' ' : ''
        out += codeFence + codePad
      }
      else out += mark.type === 'link' ? '[' : markDelims[mark.type]
      open.push(mark)
    }
    if (node.type === 'hardBreak') {
      out += '\n'
      atLineStart = true
      return
    }
    const next = nodes[index + 1]
    const nextMarks = sortMarks(next?.marks)
    const closing = marks.length && (!next || marks.some(m => !nextMarks.some(n => sameMark(m, n))))
    if (node.type === 'text' && closing && !marks.some(m => m.type === 'code')) {
      pending = /\s*$/.exec(value)![0]
      value = value.slice(0, value.length - pending.length)
    }
    let piece: string
    if (node.type === 'mergeField') piece = String(node.attrs?.expression ?? '')
    else if (marks.some(m => m.type === 'code')) piece = value
    else piece = escapeText(value, atLineStart)
    out += piece
    if (piece) atLineStart = false
  })
  while (open.length) close(open.pop()!)
  return out + pending
}

function indent(text: string, first: string, rest: string) {
  return text.split('\n').map((line, i) => (i === 0 ? first : line ? rest : '') + line).join('\n')
}

function blockMarkdown(node: DocNode): string {
  switch (node.type) {
    case 'paragraph':
      return inlineMarkdown(node.content)
    case 'heading':
      return `${'#'.repeat(Number(node.attrs?.level ?? 1))} ${inlineMarkdown(node.content)}`
    case 'blockquote':
      return blocks(node.content).split('\n').map(line => line ? `> ${line}` : '>').join('\n')
    case 'bulletList':
      return (node.content ?? []).map(item => indent(blocks(item.content, true), '- ', '  ')).join('\n')
    case 'orderedList': {
      const start = Number(node.attrs?.start ?? 1)
      return (node.content ?? []).map((item, i) => {
        const marker = `${start + i}. `
        return indent(blocks(item.content, true), marker, ' '.repeat(marker.length))
      }).join('\n')
    }
    case 'horizontalRule':
      return '---'
    case 'codeBlock': {
      const text = (node.content ?? []).map(c => c.text ?? '').join('')
      const longest = Math.max(2, ...(text.match(/`+/g) ?? []).map(r => r.length))
      const fence = '`'.repeat(longest + 1)
      return `${fence}${node.attrs?.language ?? ''}\n${text}\n${fence}`
    }
    default:
      return inlineMarkdown(node.content)
  }
}

function blocks(nodes: DocNode[] = [], tight = false) {
  return nodes.map((node, i) => (i === 0 ? '' : tight && (node.type === 'bulletList' || node.type === 'orderedList') ? '\n' : '\n\n') + blockMarkdown(node)).join('')
}

export function docToMarkdown(doc: DocNode) {
  const content = doc.content ?? []
  if (content.length === 1 && content[0]!.type === 'paragraph' && !content[0]!.content?.length) return ''
  return blocks(content)
}

function normalize(node: DocNode): unknown {
  const marks = sortMarks(node.marks).map(m => m.type === 'link' ? `link:${m.attrs?.href}` : m.type)
  const attrs = node.type === 'heading' ? { level: node.attrs?.level } : node.type === 'orderedList' ? { start: node.attrs?.start ?? 1 } : node.type === 'mergeField' ? { expression: node.attrs?.expression } : node.type === 'codeBlock' ? { language: node.attrs?.language ?? null } : undefined
  const content: unknown[] = []
  for (const child of node.content ?? []) {
    const last = content.at(-1) as { type: string, text: string, marks: string[] } | undefined
    const n = normalize(child) as { type: string, text?: string, marks: string[] }
    if (n.type === 'text' && last?.type === 'text' && last.marks.join() === n.marks.join()) last.text += n.text
    else content.push(n)
  }
  return { type: node.type, text: node.text, marks, attrs, content }
}

export function sameDoc(a: DocNode, b: DocNode) {
  return JSON.stringify(normalize(a)) === JSON.stringify(normalize(b))
}

export type MarkdownFit = 'exact' | 'rewrites' | 'unsupported'

/**
 * Whether the text can be edited visually: `exact` when it comes back unchanged, `rewrites` when the visual editor
 * would write the same document with different syntax, `unsupported` when something would be lost.
 */
export function markdownFit(text: string, tokens = true): MarkdownFit {
  if (!tokensSupported(markdown().instance.lexer(tokens ? text.replace(/\{\{[\s\S]*?\}\}/g, 'x') : text))) return 'unsupported'
  const doc = markdownToDoc(text, tokens)
  const written = docToMarkdown(doc)
  if (written === text) return 'exact'
  return sameDoc(doc, markdownToDoc(written, tokens)) && supported(doc) ? 'rewrites' : 'unsupported'
}

const supportedNodes = new Set(['doc', 'paragraph', 'text', 'hardBreak', 'mergeField', 'heading', 'blockquote', 'bulletList', 'orderedList', 'listItem', 'codeBlock', 'horizontalRule'])

function supported(node: DocNode): boolean {
  return supportedNodes.has(node.type) && (node.content ?? []).every(supported)
}

const supportedTokens = new Set(['paragraph', 'heading', 'text', 'strong', 'em', 'del', 'codespan', 'code', 'link', 'list', 'list_item', 'blockquote', 'space', 'br', 'escape', 'hr'])

function tokensSupported(tokens: { type: string, tokens?: unknown[], items?: unknown[] }[]): boolean {
  return tokens.every(t => supportedTokens.has(t.type)
    && tokensSupported((t.tokens ?? []) as typeof tokens)
    && tokensSupported((t.items ?? []) as typeof tokens))
}
