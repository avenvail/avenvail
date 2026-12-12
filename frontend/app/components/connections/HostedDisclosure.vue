<template>
	<div v-if="hosting?.destination" class="space-y-2" data-testid="hosted-disclosure">
		<p class="flex items-start gap-2 text-sm" :class="hosting.destination.hosted ? 'text-default' : 'text-muted'">
			<UIcon :name="hosting.destination.hosted ? 'i-lucide-globe' : 'i-lucide-server'" class="size-4 shrink-0 mt-0.5" />
			<span>{{ hosting.destination.hosted
				? t('connections.hostedDisclosure.hosted', { provider: hosting.provider, host: hosting.destination.host, what: what ?? t('connections.hostedDisclosure.data') })
				: t('connections.hostedDisclosure.local', { host: hosting.destination.host, what: what ?? t('connections.hostedDisclosure.data') }) }}</span>
		</p>
		<div v-if="use && hosting.destination.hosted" class="ps-6">
			<p v-if="confirmed" class="text-meta text-muted flex items-center gap-1" data-testid="hosted-disclosure-confirmed">
				<UIcon name="i-lucide-check" class="size-3.5" />
				{{ t('connections.hostedDisclosure.confirmed') }}
			</p>
			<UButton
				v-else
				size="sm"
				color="neutral"
				variant="outline"
				:label="t('connections.hostedDisclosure.confirm', { host: hosting.destination.host })"
				:loading="busy"
				data-testid="hosted-disclosure-confirm"
				@click="confirm"
			/>
		</div>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{
	connectionId: string
	/** Asks for a confirmation for this use (automatic, member, bulk or workflow) when the destination is hosted. */
	use?: 'automatic' | 'member' | 'bulk' | 'workflow'
	/** What goes there, such as "Recordings". */
	what?: string
}>()
const confirmed = defineModel<boolean>('confirmed', { default: false })

const { t } = useI18n()
const notifyError = useErrorToast()
const hosting = ref<Api.ConnectionHostingItem | null>(null)
const busy = ref(false)

async function load() {
	try {
		hosting.value = (await Api.getConnectionHosting({ path: { id: props.connectionId } })).data
		confirmed.value = !hosting.value.destination?.hosted || (!!props.use && hosting.value.uses.includes(props.use))
	}
	catch {
		hosting.value = null
		confirmed.value = false
	}
}

watch(() => [props.connectionId, props.use], load, { immediate: true })

async function confirm() {
	if (!hosting.value?.destination || !props.use) return
	busy.value = true
	try {
		hosting.value = (await Api.confirmConnectionHosting({ path: { id: props.connectionId }, body: { use: props.use, destination: hosting.value.destination.origin } })).data
		confirmed.value = hosting.value.uses.includes(props.use)
	}
	catch (e) {
		notifyError(t('connections.hostedDisclosure.confirmError'), e)
		await load()
	}
	finally {
		busy.value = false
	}
}

defineExpose({ reload: load })
</script>
