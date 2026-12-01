const unary = new Set(['exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty'])

export function useStepSummary() {
  const { t, te } = useI18n()
  const catalogue = useWorkflowNodes()
  const { byId: tagsById } = useTags()
  const { path: folderPath } = useFolders()

  function field(name: string) {
    const key = `automations.fields.${name}`
    return te(key) ? t(key) : name
  }

  function refText(path: string, sourceLabel: (source: string) => string) {
    const parts = path.split('.')
    if (parts[0] === 'steps') return [sourceLabel(parts[1] ?? ''), ...parts.slice(2).map(field)].join(' › ')
    if (parts[0] === 'subject' || parts[0] === 'trigger') return parts.slice(1).map(field).join(' › ')
    return parts.map(field).join(' › ')
  }

  function templateText(template: string) {
    return template.replace(/\{\{\s*([\w.]+)[^}]*\}\}/g, (_, path: string) => `{${field(path.split('.').pop() ?? path)}}`)
  }

  function value(v: unknown, sourceLabel: (source: string) => string): string {
    if (v === undefined || v === null || v === '') return ''
    if (isRefBinding(v)) return refText(v.ref, sourceLabel)
    if (isTemplate(v)) return templateText(v.template)
    if (Array.isArray(v)) return v.map(x => value(x, sourceLabel)).filter(Boolean).join(', ')
    if (typeof v === 'object') return ''
    return typeof v === 'string' && v.includes('{{') ? templateText(v) : String(v)
  }

  function tags(list: unknown) {
    return Array.isArray(list) ? list.map(x => tagsById.value.get((x as { id?: string })?.id ?? '')?.name).filter(Boolean) as string[] : []
  }

  function folder(ref: unknown) {
    const id = (ref as { id?: string } | null)?.id
    return id ? folderPath(id).map(f => f.name).join('/') : ''
  }

  function duration(iso: unknown) {
    if (typeof iso !== 'string') return ''
    const m = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$/.exec(iso)
    if (!m) return iso
    const units: [string | undefined, string][] = [[m[1], 'days'], [m[2], 'hours'], [m[3], 'minutes'], [m[4], 'seconds']]
    return units.filter(([n]) => n && Number(n) > 0).map(([n, unit]) => t(`automations.summary.${unit}`, Number(n))).join(' ')
  }

  function joined(items: string[], max = 3) {
    if (items.length <= max) return items.join(', ')
    return t('automations.summary.more', { items: items.slice(0, max).join(', '), n: items.length - max })
  }

  function rule(r: Record<string, unknown>, node: NodeItem | undefined, sourceLabel: (source: string) => string) {
    const operator = typeof r.operator === 'string' ? catalogue.enumLabel(node, ['rules', 'operator'], r.operator) : ''
    const left = value(r.value, sourceLabel)
    if (!left || !operator) return ''
    return unary.has(String(r.operator)) ? `${left} ${operator}` : `${left} ${operator} ${value(r.operand, sourceLabel) || '…'}`
  }

  /** A short, human summary of what a step is set to do, or '' when there's nothing useful to say. */
  function summarize(step: StepDefinition, sourceLabel: (source: string) => string): string {
    const node = catalogue.find(step.type)
    const s = (step.settings ?? {}) as Record<string, unknown>
    switch (node?.id) {
      case 'tessra.core.manual':
        return t('automations.summary.manual')
      case 'tessra.core.file-uploaded': {
        const types = Array.isArray(s.mimeTypes) && s.mimeTypes.length ? joined(s.mimeTypes as string[]) : t('automations.summary.anyFile')
        const where = folder(s.folder)
        return where ? t('automations.summary.inFolder', { what: types, folder: where }) : types
      }
      case 'tessra.core.tag-added':
        return joined(tags(s.tags)) || t('automations.summary.anyTag')
      case 'tessra.core.condition': {
        const rules = Array.isArray(s.rules) ? (s.rules as Record<string, unknown>[]).map(r => rule(r, node, sourceLabel)).filter(Boolean) : []
        if (!rules.length) return ''
        const glue = s.match === 'any' ? t('automations.summary.or') : t('automations.summary.and')
        return rules.length > 2 ? t('automations.summary.more', { items: rules[0], n: rules.length - 1 }) : rules.join(` ${glue} `)
      }
      case 'tessra.core.switch': {
        const on = value(s.value, sourceLabel)
        return on ? t('automations.summary.switch', { value: on }) : ''
      }
      case 'tessra.core.set-values':
        return Array.isArray(s.values) ? joined((s.values as { name?: string }[]).map(v => v.name ?? '').filter(Boolean)) : ''
      case 'tessra.core.rename': {
        const name = value(s.name, sourceLabel)
        return name ? t('automations.summary.to', { value: name }) : ''
      }
      case 'tessra.core.add-tags':
      case 'tessra.core.remove-tags': {
        const names = [...tags(s.tags), value(s.names, sourceLabel)].filter(Boolean)
        return joined(names)
      }
      case 'tessra.core.move-to-folder': {
        const base = folder(s.folder)
        const sub = value(s.createPath, sourceLabel)
        const target = [base, sub].filter(Boolean).join('/')
        return t('automations.summary.to', { value: target || t('automations.summary.allFiles') })
      }
      case 'tessra.core.create-share': {
        const life = duration(s.expiresIn)
        return life ? t('automations.summary.expires', { duration: life }) : t('automations.summary.noExpiry')
      }
      case 'tessra.core.wait': {
        const life = duration(s.duration)
        if (life) return t('automations.summary.for', { duration: life })
        const until = value(s.until, sourceLabel)
        return until ? t('automations.summary.until', { value: until }) : ''
      }
      case 'tessra.core.stop':
        return value(s.reason, sourceLabel)
    }
    const required = node?.settings.required ?? []
    for (const key of required) {
      const text = value(s[key], sourceLabel)
      if (text) return text
    }
    return ''
  }

  return { summarize }
}
