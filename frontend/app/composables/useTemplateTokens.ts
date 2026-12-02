import type { InjectionKey, Ref } from 'vue'

export type TokenState = 'ok' | 'maybe' | 'missing' | 'invalid'

export interface TokenInfo {
  path: string
  label: string
  trail: string
  source: string
  sourceName: string
  type?: ValueType
  icon: string
  state: TokenState
  filters: TemplateFilter[]
  description?: string | null
}

export interface TemplateEditorContext {
  info: (expression: string) => TokenInfo
  choices: () => ValueChoice[]
  sourceLabel: (source: string) => string
  readonly: () => boolean
  openAt: Ref<number | null>
  focus: () => void
}

export const templateEditorKey: InjectionKey<TemplateEditorContext> = Symbol('template-editor')

function trailOf(choices: ValueChoice[], path: string): ValueChoice[] {
  for (const choice of choices) {
    if (choice.path === path) return [choice]
    if (choice.children && path.startsWith(`${choice.path}.`)) {
      const rest = trailOf(choice.children, path)
      if (rest.length) return [choice, ...rest]
    }
  }
  return []
}

export function useTemplateTokens(choices: () => ValueChoice[], sourceLabel: (source: string) => string, sourceIcon?: (source: string) => string | undefined) {
  const { t, te } = useI18n()

  function field(name: string) {
    const key = `automations.fields.${name}`
    return te(key) ? t(key) : humanizeKey(name)
  }

  function choiceLabel(choice: ValueChoice) {
    return choice.title || field(choice.label)
  }

  function sourceOf(path: string) {
    const parts = path.split('.')
    return parts[0] === 'steps' ? parts[1] ?? '' : parts[0] === 'trigger' ? triggerId : parts[0] ?? ''
  }

  function iconOf(source: string) {
    if (source === 'subject') return 'i-lucide-file'
    if (source === triggerId) return 'i-lucide-zap'
    if (source === 'run') return 'i-lucide-play'
    if (source === 'owner') return 'i-lucide-user'
    return sourceIcon?.(source) || 'i-lucide-braces'
  }

  function concise(path: string) {
    const trail = trailOf(choices(), path)
    const source = sourceOf(path)
    if (!trail.length) {
      const parts = path.split('.').slice(path.startsWith('steps.') ? 2 : 1)
      return { trail, labels: parts.length ? parts.map(field) : [sourceLabel(source)] }
    }
    const [top] = trail
    if (top!.source === 'subject') return { trail, labels: trail.length > 1 ? trail.slice(1).map(choiceLabel) : [t('automations.values.currentFile')] }
    if (top!.source === 'run' || top!.source === 'owner') return { trail, labels: [sourceLabel(top!.source), ...trail.map(choiceLabel)] }
    return { trail, labels: trail.map(choiceLabel) }
  }

  function describe(expression: string, ambiguous?: Set<string>): TokenInfo {
    const parsed = parseExpression(expression)
    const source = sourceOf(parsed.path)
    const sourceName = parsed.error === 'path' ? '' : sourceLabel(source)
    const { trail, labels } = concise(parsed.path)
    const leaf = trail.at(-1)
    const short = labels.join(' › ')
    const label = parsed.error === 'path' ? expression.slice(2, -2).trim() || expression : ambiguous?.has(short) && !short.startsWith(sourceName) ? `${sourceName} › ${short}` : short
    const state: TokenState = parsed.error ? 'invalid' : !leaf ? 'missing' : leaf.mayBeMissing ? 'maybe' : 'ok'
    return {
      path: parsed.path,
      label,
      trail: [sourceName, ...labels].filter(Boolean).join(' › '),
      source,
      sourceName,
      type: leaf?.type,
      icon: state === 'invalid' || state === 'missing' ? 'i-lucide-triangle-alert' : iconOf(source),
      state,
      filters: parsed.filters,
      description: leaf?.description,
    }
  }

  /** Labels shared by different paths among the given expressions, which then show their source. */
  function ambiguousLabels(expressions: string[]) {
    const byLabel = new Map<string, Set<string>>()
    for (const expression of expressions) {
      const parsed = parseExpression(expression)
      if (parsed.error === 'path') continue
      const short = concise(parsed.path).labels.join(' › ')
      byLabel.set(short, (byLabel.get(short) ?? new Set()).add(parsed.path))
    }
    return new Set([...byLabel].filter(([, paths]) => paths.size > 1).map(([label]) => label))
  }

  return { describe, ambiguousLabels, choiceLabel }
}
