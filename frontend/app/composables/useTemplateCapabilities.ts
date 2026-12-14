/** Names for what workflow templates need. Capabilities from other plugins fall back to their catalogue name. */
export function useTemplateCapabilities() {
	const { t } = useI18n()
	const { capabilityName } = useConnections()

	function capabilityLabel(id: string) {
		const known = templateCapability(id)
		return known ? t(`automations.templates.capabilities.${known.key}`) : capabilityName(id)
	}

	return { capabilityLabel }
}
