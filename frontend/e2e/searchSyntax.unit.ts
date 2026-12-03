import { expect, test } from '@playwright/test'
import { formatSearchFilter, hasSearchWords, quoteSearchValue, removeSearchParts, withSearchFilters, type SearchPart } from '../app/utils/searchSyntax'

function part(q: string, text: string, kind: SearchPart['kind'] = 'filter'): SearchPart {
  const start = q.indexOf(text)
  return { start, length: text.length, kind, negated: false, key: null, op: null, values: [], quoted: [], property: null, fieldId: null, fieldType: null, label: null, ids: [], problem: null }
}

test('values are quoted only when they need it', () => {
  expect(quoteSearchValue('cat')).toBe('cat')
  expect(quoteSearchValue('black cat')).toBe('"black cat"')
  expect(quoteSearchValue('a,b')).toBe('"a,b"')
  expect(quoteSearchValue('>3')).toBe('">3"')
  expect(quoteSearchValue('say "hi" \\ bye')).toBe('"say \\"hi\\" \\\\ bye"')
  expect(quoteSearchValue('')).toBe('""')
})

test('filters are written in the grammar of ADR 0014', () => {
  expect(formatSearchFilter({ key: 'tag', op: ':', negated: false, values: ['a', 'b c'] })).toBe('tag:a,"b c"')
  expect(formatSearchFilter({ key: 'rating', op: '>=', negated: false, values: ['3', '9'] })).toBe('rating>=3')
  expect(formatSearchFilter({ key: 'note', op: ':', negated: true, values: [] })).toBe('-note:')
})

test('filters are replaced without touching words', () => {
  const q = 'cat  tag:pets "black cat" rating>3'
  const parts = [part(q, 'tag:pets'), part(q, '"black cat"', 'phrase'), part(q, 'rating>3')]
  expect(removeSearchParts(q, [parts[0]!])).toBe('cat "black cat" rating>3')
  expect(withSearchFilters(q, parts, [{ key: 'in', op: ':', negated: false, values: ['Work/Shots'] }, '-x:y'])).toBe('cat "black cat" in:Work/Shots -x:y')
})

test('words are told apart from filters and exclusions', () => {
  expect(hasSearchWords('cat')).toBe(true)
  expect(hasSearchWords('"black cat"')).toBe(true)
  expect(hasSearchWords('tag:"black cat" rating>3 -dog -"wet dog"')).toBe(false)
  expect(hasSearchWords('tag:pets cat')).toBe(true)
  expect(hasSearchWords('- !!')).toBe(false)
  expect(hasSearchWords('')).toBe(false)
})
