/** A value a test run resolved, as the Test tab shows it: text quoted, missing values named, attachments by kind. */
export function useTestValue() {
	const { t } = useI18n()

	function display(v: unknown): string {
		if (v === undefined) return t('automations.conditions.test.missing')
		if (v === null) return 'null'
		if (typeof v === 'string') return t('automations.conditions.quoted', { value: v })
		if (typeof v === 'boolean') return t(`automations.conditions.${v}`)
		if (typeof v === 'number') return String(v)
		if (Array.isArray(v)) return v.length ? v.map(display).join(', ') : '[]'
		const o = v as Record<string, unknown>
		if (o.type === 'attachment' || o.type === 'working-attachment') return t('automations.conditions.test.attachmentText')
		if (typeof o.name === 'string') return o.name
		return JSON.stringify(v)
	}

	return display
}
