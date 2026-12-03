import { expect, test } from '@playwright/test'
import { docToMarkdown, markdownFit, markdownToDoc } from '../app/editor/markdown'

const exact = [
  '',
  'Uploaded {{ subject.name }}',
  'New upload: {{ steps.save.file.name }} ({{ steps.save.file.size | size }})',
  '## New screenshot uploaded\n\nA new screenshot has been processed.\n\n- **Category:** {{ steps.classify.label }}\n- **Filename:** {{ steps.save.name }}\n\n[View screenshot]({{ steps.save.shareUrl }})',
  'line one\nline two\n{{ subject.name }}',
  'first\n\nsecond',
  '**bold {{ subject.name }}** and *italic* and ~~gone~~',
  '`code {{ subject.name }}` and `` a`b ``',
  '1. one\n2. two {{ subject.size }}',
  '> quoted {{ subject.name }}\n> more',
  '```\nraw {{ subject.name }} *not bold*\n```',
  'snake_case_name and file_{{ subject.name }}',
  '[INFO] {{ subject.name }} (copy)',
  'a < b and <@123> and @everyone',
  'Price: 5 * 3',
  '{{ trigger.content.receivedAt | date: \'yyyy-MM-dd\' }} {{ subject.name | replace: \'*\', \'_\' }}',
  '[Open]({{ steps.save.shareUrl }}) or [docs](https://docs.avenvail.dev/x_y)',
  '### Heading with {{ subject.name }}',
  '- a\n  - nested',
  'See https://docs.avenvail.dev/x_y for more',
  'above\n\n---\n\nbelow',
  '- [Open it](https://files.example.com/{{ subject.id }})',
  'Open https://files.example.com/{{ subject.id }} now',
]

test('everyday Markdown templates come back unchanged', () => {
  for (const text of exact) {
    const written = docToMarkdown(markdownToDoc(text))
    expect(written, JSON.stringify(text)).toBe(text.replace(/\\\*/g, '\\*'))
    expect(markdownFit(text), JSON.stringify(text)).toBe('exact')
  }
})

test('placeholders become merge fields with their marks', () => {
  const doc = markdownToDoc('**A {{ subject.name | upper }}**')
  const para = doc.content![0]!
  expect(para.content!.map(n => n.type)).toEqual(['text', 'mergeField'])
  expect(para.content![1]!.attrs!.expression).toBe('{{ subject.name | upper }}')
  expect(para.content![1]!.marks!.map(m => m.type)).toEqual(['bold'])
})

test('links keep dynamic destinations', () => {
  const doc = markdownToDoc('[View]({{ steps.save.shareUrl }})')
  expect(doc.content![0]!.content![0]!.marks![0]!.attrs!.href).toBe('{{ steps.save.shareUrl }}')
})

test('literal characters typed in the visual editor are escaped', () => {
  const doc = { type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: '# not a heading *star* _under_ [x](y) &amp;' }] }] }
  const written = docToMarkdown(doc)
  expect(markdownToDoc(written).content![0]!.content).toEqual([{ type: 'text', text: '# not a heading *star* _under_ [x](y) &amp;' }])
})

test('spaces at mark edges move outside the delimiters', () => {
  const doc = { type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: 'Category: ', marks: [{ type: 'bold' }] },
    { type: 'mergeField', attrs: { expression: '{{ x.y }}' } },
  ] }] }
  expect(docToMarkdown(doc)).toBe('**Category:** {{ x.y }}')
})

test('other syntax is reported instead of being rewritten silently', () => {
  expect(markdownFit('* star bullet')).toBe('rewrites')
  expect(markdownFit('a &lt; b')).toBe('rewrites')
  expect(markdownFit('<b>bold</b>')).toBe('unsupported')
  expect(markdownFit('| a | b |\n|---|---|\n| 1 | 2 |')).toBe('unsupported')
  expect(markdownFit('![img](x.png)')).toBe('unsupported')
})
