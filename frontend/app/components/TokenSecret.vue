<template>
	<div class="space-y-4">
		<UAlert
			color="warning" variant="subtle" icon="i-lucide-triangle-alert"
			:title="t('tokenSecret.warningTitle')"
			:description="t('tokenSecret.warningBody')"
		/>
		<UFormField :label="created.name">
			<div class="flex gap-2">
				<UInput :model-value="created.token" readonly class="flex-1 font-mono" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
				<AppIconButton icon="i-lucide-copy" variant="outline" :label="t('tokenSecret.copyToken')" @click="copy(created.token, t('tokenSecret.tokenCopied'))" />
			</div>
		</UFormField>

		<template v-if="canUpload && info">
			<UFormField :label="t('clients.pick')" name="client">
				<USelect v-model="client" :items="clientItems" class="w-full sm:w-72" data-testid="client-select" />
			</UFormField>
			<UFormField v-if="canShare && config" :label="t('clients.copiedLink.label')" name="copiedLink">
				<URadioGroup v-model="link" :items="linkItems" data-testid="copied-link" />
			</UFormField>
			<div class="space-y-3 rounded-md border border-default p-3">
				<div v-if="config" class="space-y-2">
					<div class="flex flex-wrap gap-2">
						<UButton icon="i-lucide-download" @click="downloadText(config)">
							{{ t(`clients.${client}.download`) }}
						</UButton>
						<UButton v-if="shortener" icon="i-lucide-link-2" color="neutral" variant="outline" data-testid="download-shortener" @click="downloadText(shortener)">
							{{ t('clients.sharex.downloadShortener') }}
						</UButton>
					</div>
					<p class="text-xs text-muted">
						{{ t('clients.fileHint', { file: config.fileName, url: info.uploadUrl }) }}
					</p>
					<p v-if="shortener" class="text-xs text-muted">
						{{ t('clients.sharex.shortenerHint', { file: shortener.fileName }) }}
					</p>
				</div>
				<div v-else class="flex gap-2">
					<pre class="flex-1 min-w-0 overflow-x-auto rounded-md bg-elevated px-3 py-2 text-code">{{ curl }}</pre>
					<AppIconButton icon="i-lucide-copy" variant="outline" :label="t('tokenSecret.copyCurl')" @click="copy(curl, t('tokenSecret.commandCopied'))" />
				</div>
				<ClientSteps :client="client" />
				<AppDocsLink :path="`/getting-started/${client === 'sharex' ? 'sharex' : 'other-clients'}`" />
			</div>
			<UFormField :label="t('sharexTest.label')" :help="t('sharexTest.help')">
				<ShareXTest :token="created.token" />
			</UFormField>
		</template>
	</div>
</template>

<script setup lang="ts">
const props = withDefaults(defineProps<{ created: CreatedToken, info: InstanceInfo | null, initialClient?: UploadClient, initialLink?: CopiedLink }>(), { initialClient: 'sharex', initialLink: 'file' })
const { t } = useI18n()
const toast = useToast()

const client = ref<UploadClient>(props.initialClient)
const clientItems = computed(() => uploadClients.map(c => ({ value: c.id, label: t(`clients.${c.id}.name`), icon: c.icon })))
const canUpload = computed(() => props.created.scopes.includes('upload:create'))
const canShare = computed(() => props.created.scopes.includes('shares:create'))
const link = ref<CopiedLink>(props.initialLink)
const linkItems = computed(() => (['file', 'page'] as const).map(value => ({ value, label: t(`clients.copiedLink.${value}.label`), description: t(`clients.copiedLink.${value}.description`) })))
const config = computed(() => props.info ? clientConfig(client.value, props.info, props.created.token, canShare.value ? link.value : 'file') : null)
const shortener = computed(() => props.info && client.value === 'sharex' && props.created.scopes.includes('shares:create') ? shortenerConfig(props.info, props.created.token) : null)
const curl = computed(() => props.info ? curlExample(props.info, props.created.token) : '')

async function copy(text: string, title: string) {
	await navigator.clipboard.writeText(text)
	toast.add({ title, color: 'success', icon: 'i-lucide-check' })
}
</script>
