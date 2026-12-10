/** How a search match is described wherever matches are shown: the Files page and the search palette. */
export function useMatchLabels() {
	const { t, te } = useI18n()

	function label(m: SearchMatch) {
		const name = m.sourceName ?? ''
		if (m.kind === 'tag') return t('files.matchTag', { name })
		if (m.kind === 'field') return t('files.matchField', { name })
		const key = m.from ? `automationNodes.${m.from}.name` : null
		const step = key && te(key, 'en') ? t(key) : m.fromName ?? null
		return step ? t('files.matchFrom', { name, step }) : t('files.matchIn', { name })
	}

	function icon(m: SearchMatch) {
		if (m.kind === 'tag') return 'i-lucide-tag'
		if (m.kind === 'field') return 'i-lucide-text-cursor-input'
		return m.fromIcon ?? 'i-lucide-paperclip'
	}

	/** Every match beyond the name, one per line, for a tooltip. */
	function title(matches: SearchMatch[]) {
		return matches.filter(m => m.kind !== 'name').map(m => `${label(m)}: ${m.parts.map(p => p.text).join('').trim()}`).join('\n')
	}

	return { label, icon, title }
}
