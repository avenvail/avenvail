<template>
	<div class="flex items-start gap-2 text-sm text-muted" data-testid="step-external">
		<UIcon name="i-lucide-globe" class="size-4 shrink-0 mt-0.5" />
		<div class="space-y-0.5">
			<p>{{ note }}</p>
			<p v-if="email && node.dataTransmitted !== 'none'" class="text-default" data-testid="step-sends-email">
				{{ t(`automations.inspector.sendsEmail.${email}`) }}
			</p>
			<p v-if="node.retrySafety !== 'safe'" class="text-meta">
				{{ t(`automations.inspector.retry.${node.retrySafety}`) }}
			</p>
		</div>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ node: NodeItem, settings: Record<string, unknown>, email?: 'run' | 'file' }>()
const { t } = useI18n()
const catalogue = useWorkflowNodes()
const store = useConnections()
store.ensure().catch(() => {})

const properties = computed(() => Object.entries(props.node.settings.properties ?? {}))
const destination = computed(() => {
	const key = properties.value.find(([, s]) => s['x-type'] === 'connection')?.[0]
	const id = key ? (props.settings[key] as { id?: string } | undefined)?.id : undefined
	const connection = id ? store.byId.value.get(id) : undefined
	let host = ''
	try {
		host = connection?.endpoint ? new URL(connection.endpoint).host : ''
	}
	catch {
		host = connection?.endpoint ?? ''
	}
	return { connection, host }
})

const sent = computed(() => properties.value
	.filter(([key, s]) => (s['x-type'] === 'content' || s['x-type'] === 'text' || s['x-type'] === 'attachment' || s['x-type'] === 'working-attachment') && props.settings[key] != null && isVisible(s, props.settings, props.node.settings.properties))
	.map(([key, s]) => catalogue.settingTitle(props.node, [key], s).toLowerCase()))

const note = computed(() => {
	const node = props.node
	const where = destination.value.connection
		? (destination.value.host ? t('automations.inspector.toHost', { name: destination.value.connection.name, host: destination.value.host }) : destination.value.connection.name)
		: t('automations.inspector.toService')
	if (node.dataTransmitted === 'none') return t('automations.inspector.changesOutside', { where })
	const sendsContent = properties.value.some(([key, s]) => s['x-type'] === 'content' && props.settings[key] != null)
	const data = sent.value.length
		? t('automations.inspector.data.settings', { items: sent.value.join(', ') })
		: t(`automations.inspector.data.${sendsContent ? 'file-content' : node.dataTransmitted}`)
	return t('automations.inspector.sendsTo', { data, where })
})
</script>
