/** Client side of the search syntax in docs/adr/0014-search-syntax.md. Parsing happens on the server; this only writes queries. */

export type SearchOp = ':' | '>' | '>=' | '<' | '<='

export interface SearchProblem {
  code: string
  message: string
  args: Record<string, unknown>
}

export interface SearchPart {
  start: number
  length: number
  kind: 'word' | 'phrase' | 'filter'
  negated: boolean
  key: string | null
  op: SearchOp | null
  values: string[]
  quoted: boolean[]
  property: 'tag' | 'type' | 'in' | 'field' | null
  fieldId: string | null
  fieldType: FieldType | null
  label: string | null
  ids: string[]
  problem: SearchProblem | null
}

export interface SearchQueryResult {
  parts: SearchPart[]
  problems: SearchProblem[]
}

/** A filter to write into the query. */
export interface SearchFilter {
  key: string
  op: SearchOp
  negated: boolean
  values: string[]
}

export const reservedSearchKeys = ['tag', 'type', 'in']

/** Writes a value bare when the server reads it back unchanged, quoted otherwise. */
export function quoteSearchValue(value: string) {
  return value.length > 0 && /^[^\s",<>][^\s",]*$/.test(value)
    ? value
    : `"${value.replace(/\\/g, '\\\\').replace(/"/g, '\\"')}"`
}

export function formatSearchFilter(filter: SearchFilter) {
  const values = filter.op === ':' ? filter.values.map(quoteSearchValue).join(',') : quoteSearchValue(filter.values[0] ?? '')
  return `${filter.negated ? '-' : ''}${filter.key}${filter.op}${values}`
}

function tidy(q: string) {
  return q.replace(/\s+/g, ' ').trim()
}

/** The query without the given parts. */
export function removeSearchParts(q: string, parts: SearchPart[]) {
  let result = q
  for (const part of [...parts].sort((a, b) => b.start - a.start)) {
    result = result.slice(0, part.start) + ' ' + result.slice(part.start + part.length)
  }
  return tidy(result)
}

/** Replaces every filter of the query with `filters` (or raw filter text), keeping its words and phrases. */
export function withSearchFilters(q: string, parts: SearchPart[], filters: (SearchFilter | string)[]) {
  const words = removeSearchParts(q, parts.filter(p => p.kind === 'filter'))
  return tidy([words, ...filters.map(f => typeof f === 'string' ? f : formatSearchFilter(f))].join(' '))
}

function skipQuoted(q: string, i: number) {
  i++
  while (i < q.length) {
    if (q[i] === '\\' && (q[i + 1] === '"' || q[i + 1] === '\\')) i += 2
    else if (q[i++] === '"') break
  }
  return i
}

/**
 * Whether the query has words or phrases to rank by. Mirrors the server's tokenizer closely enough to switch the sort
 * at once, without waiting for the parsed query.
 */
export function hasSearchWords(q: string) {
  let i = 0
  while (i < q.length) {
    if (/\s/.test(q[i]!)) {
      i++
      continue
    }
    const negated = q[i] === '-'
    if (negated) i++
    if (q[i] === '"') {
      const start = i
      i = skipQuoted(q, i)
      if (!negated && /[\p{L}\p{N}]/u.test(q.slice(start, i))) return true
      continue
    }
    const key = /^[a-z0-9][a-z0-9_-]{0,39}(:|>=|<=|>|<)/i.exec(q.slice(i))
    if (key) {
      i += key[0].length
      while (i < q.length && !/\s/.test(q[i]!)) i = q[i] === '"' ? skipQuoted(q, i) : i + 1
      continue
    }
    const start = i
    while (i < q.length && !/\s/.test(q[i]!) && q[i] !== '"') i++
    if (!negated && /[\p{L}\p{N}]/u.test(q.slice(start, i))) return true
  }
  return false
}
