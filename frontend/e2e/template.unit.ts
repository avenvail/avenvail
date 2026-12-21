import { expect, test } from '@playwright/test'
import { docToPlain, hasUnclosedPlaceholder, parseExpression, plainToDoc, replacePath, splitTemplate } from '../app/utils/template'

const plain = [
	'',
	'Plain text',
	'{{ subject.name }}',
	'A {{ subject.name }}{{ subject.size }} B',
	'  leading and trailing  ',
	'tabs\tand  double  spaces',
	'line one\nline two',
	'\n\nblank lines around\n\n',
	'trailing newline\n',
	'{{ subject.name }}\n{{ subject.size }}',
	'\n{{ subject.name }}\n',
	'Shot {{ trigger.content.receivedAt | date: \'yyyy-MM-dd HH:mm\' }}',
	'{{subject.name|lower|replace:"a","b"}}',
	'{{ steps.gone.label }} kept',
	'{{ not a path }} and {{ subject.name | nope }}',
	'{{ subject.name\n| upper }} spans lines',
	'unclosed {{ subject.name and }} stray',
	'single { brace } and }} close',
	'{{}}',
	'emoji 🎉 and ünïcödé',
	'windows\r\nline',
]

test('plain templates survive a round trip unchanged', () => {
	for (const text of plain) expect(docToPlain(plainToDoc(text)), JSON.stringify(text)).toBe(text)
})

test('placeholders become one node each, including repeats', () => {
	const doc = plainToDoc('{{ subject.name }} and {{ subject.name }}\n{{ subject.size }}')
	expect(doc.content).toHaveLength(2)
	const first = doc.content![0]!.content!
	expect(first.map(n => n.type)).toEqual(['mergeField', 'text', 'mergeField'])
	expect(first[0]!.attrs!.expression).toBe('{{ subject.name }}')
	expect(doc.content![1]!.content![0]!.attrs!.expression).toBe('{{ subject.size }}')
})

test('a placeholder spanning lines stays one token', () => {
	const doc = plainToDoc('a {{ subject.name\n| upper }} b')
	expect(doc.content).toHaveLength(1)
	expect(doc.content![0]!.content!.map(n => n.type)).toEqual(['text', 'mergeField', 'text'])
})

test('splitting keeps text and expressions in order', () => {
	expect(splitTemplate('a{{ x }}b{{y}}')).toEqual([{ text: 'a' }, { expression: '{{ x }}' }, { text: 'b' }, { expression: '{{y}}' }])
})

test('expressions parse like the backend', () => {
	expect(parseExpression('{{ subject.name }}')).toMatchObject({ path: 'subject.name', filters: [], error: null })
	expect(parseExpression('{{ trigger.content.receivedAt | date: \'yyyy|MM\' | default: "none" }}')).toMatchObject({
		path: 'trigger.content.receivedAt',
		filters: [{ name: 'date', args: ['yyyy|MM'] }, { name: 'default', args: ['none'] }],
		error: null,
	})
	expect(parseExpression('{{ subject.name | truncate: 40 }}').filters).toEqual([{ name: 'truncate', args: ['40'] }])
	expect(parseExpression('{{ steps.save-file.file.name }}').error).toBeNull()
	expect(parseExpression('{{ not a path }}').error).toBe('path')
	expect(parseExpression('{{ subject.name | shout }}').error).toBe('filter')
	expect(parseExpression('{{ subject.name | optional | json }}')).toMatchObject({ filters: [{ name: 'optional', args: [] }, { name: 'json', args: [] }], error: null })
	expect(parseExpression('{{ steps.x.due | add: -1, \'months\' }}')).toMatchObject({ filters: [{ name: 'add', args: ['-1', 'months'] }], error: null })
	expect(parseExpression('{{ steps.x.due | add: 30 }}').error).toBeNull()
	expect(parseExpression('{{ steps.x.due | add: -1, months }}').error).toBe('add')
	expect(parseExpression('{{ steps.x.due | add: 1, \'hours\' }}').error).toBe('add')
	expect(parseExpression('{{ steps.x.due | add: \'soon\' }}').error).toBe('add')
	expect(parseExpression('{{ steps.x.due | add: 20000 }}').error).toBe('add')
	expect(parseExpression('{{ steps.x.due | add }}').error).toBe('add')
})

test('replacing a path keeps filters and spacing', () => {
	expect(replacePath('{{ subject.name | upper }}', 'subject.size')).toBe('{{ subject.size | upper }}')
	expect(replacePath('{{subject.name|date:\'yyyy\'}}', 'run.startedAt')).toBe('{{run.startedAt|date:\'yyyy\'}}')
	expect(replacePath('{{ steps.gone.label }}', 'steps.sort.label')).toBe('{{ steps.sort.label }}')
})

test('unclosed braces are detected', () => {
	expect(hasUnclosedPlaceholder('a {{ b }} c')).toBe(false)
	expect(hasUnclosedPlaceholder('a {{ b')).toBe(true)
	expect(hasUnclosedPlaceholder('a }} b')).toBe(true)
})
