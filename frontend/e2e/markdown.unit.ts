import { expect, test } from '@playwright/test'
import { docToMarkdown, markdownFit, markdownToDoc } from '../app/editor/markdown'

const exact = [
	'',
	'Uploaded {{ subject.name }}',
	'New upload: {{ steps.save.file.name }} ({{ steps.save.file.size | size }})',
	'## New screenshot uploaded\n\nA new screenshot has been processed.\n\n- **Category:** {{ steps.classify.label }}\n- **Filename:** {{ steps.save.name }}\n\n[View screenshot]({{ steps.save.shareUrl }})',
	'line one\nline two\n{{ subject.name }}',
	'first\n\nsecond',
	'Hello **world**\n\n- size {{ subject.size }}',
	'**bold {{ subject.name }}** and *italic* and ~~gone~~',
	'`code {{ subject.name }}` and ``a`b``',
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
	'  {{ subject.name }}\t{{ subject.size }}  \n\n {{ subject.id }}',
	' and  and {{ subject.name }}',
	'one \nthree',
	'x {{ subject.name }} y\n\nline {{ subject.size }}\n\n',
	'\n\nline\n\n',
	'a\n\n\n\nb',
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
	expect(markdownFit('`` a`b ``')).toBe('rewrites')
	expect(markdownFit('__init__')).toBe('rewrites')
	expect(markdownFit('a &lt; b')).toBe('rewrites')
	expect(markdownFit('<b>bold</b>')).toBe('unsupported')
	expect(markdownFit('| a | b |\n|---|---|\n| 1 | 2 |')).toBe('unsupported')
	expect(markdownFit('![img](x.png)')).toBe('unsupported')
})

const typed = (text: string) => ({ type: 'doc', content: [{ type: 'paragraph', content: text.split('\n').flatMap((line, i) => [...(i ? [{ type: 'hardBreak' }] : []), ...(line ? [{ type: 'text', text: line }] : [])]) }] })
const plainText = (doc: ReturnType<typeof markdownToDoc>) => (doc.content ?? []).map(p => (p.content ?? []).map(n => n.type === 'hardBreak' ? '\n' : n.text ?? '').join('')).join('\n\n')

test('typed text keeps its literal characters', () => {
	const cases = [
		'__init__ and a__b and _x_',
		'**not bold** and ~~not struck~~ and `not code`',
		'5 * 3 and [INFO] and a_b_c',
		'[x](y) and [x][y] and ![img](z)',
		'back\\slash and \\* and trailing\\',
		'&amp; and &#35; and &copy',
		'<b>tag</b> and <https://example.com>',
		'first\n# heading\n> quote\n- item\n1. item\n2) item\n---\n===\n```',
		'see https://example.com/a_b. and www.example.com',
		'| a | b |',
	]
	for (const text of cases) {
		const written = docToMarkdown(typed(text))
		expect(plainText(markdownToDoc(written, false)), JSON.stringify(written)).toBe(text)
	}
})

test('characters that cannot change the meaning are not escaped', () => {
	expect(docToMarkdown(typed('5 * 3 and [INFO] and snake_case'))).toBe('5 * 3 and [INFO] and snake_case')
	expect(docToMarkdown(typed('__init__'))).toBe('\\_\\_init\\_\\_')
	expect(docToMarkdown(typed('# not a heading'))).toBe('\\# not a heading')
})

test('random punctuation survives a round trip', () => {
	const chars = 'ab _*~`[]()<>!#&;\\-+=.:|{}\n1'
	let seed = 1
	const next = () => (seed = (seed * 48271) % 2147483647) / 2147483647
	for (let n = 0; n < 400; n++) {
		const text = Array.from({ length: 4 + Math.floor(next() * 16) }, () => chars[Math.floor(next() * chars.length)]).join('')
			.replace(/\{\{|\}\}/g, '{').replace(/^\s+|\s+$/gm, '').replace(/\n+/g, '\n').trim()
		if (!text) continue
		const written = docToMarkdown(typed(text))
		expect(plainText(markdownToDoc(written, false)), JSON.stringify({ text, written })).toBe(text)
	}
})
