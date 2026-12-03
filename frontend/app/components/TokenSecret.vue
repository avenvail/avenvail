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
				<UButton icon="i-lucide-copy" color="neutral" variant="outline" :aria-label="t('tokenSecret.copyToken')" @click="copy(created.token, t('tokenSecret.tokenCopied'))" />
			</div>
		</UFormField>

		<template v-if="canUpload && info">
			<div class="space-y-2">
				<UButton icon="i-lucide-download" @click="downloadSxcu(info, created)">
					{{ t('tokenSecret.downloadSharex') }}
				</UButton>
				<i18n-t keypath="tokenSecret.sharexHint" tag="p" class="text-xs text-muted">
					<template #file>
						<code>.sxcu</code>
					</template>
					<template #url>
						{{ info.uploadUrl }}
					</template>
				</i18n-t>
			</div>
			<UFormField :label="t('sharexTest.label')" :help="t('sharexTest.help')">
				<ShareXTest :token="created.token" />
			</UFormField>
			<UFormField :label="t('tokenSecret.curlLabel')" :help="t('tokenSecret.curlHelp')">
				<div class="flex gap-2">
					<pre class="flex-1 min-w-0 overflow-x-auto rounded-md bg-elevated px-3 py-2 text-code">{{ curl }}</pre>
					<UButton icon="i-lucide-copy" color="neutral" variant="outline" :aria-label="t('tokenSecret.copyCurl')" @click="copy(curl, t('tokenSecret.commandCopied'))" />
				</div>
			</UFormField>
		</template>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ created: CreatedToken, info: InstanceInfo | null }>()
const { t } = useI18n()
const toast = useToast()

const canUpload = computed(() => props.created.scopes.includes('upload:create'))
const curl = computed(() => props.info ? curlExample(props.info, props.created.token) : '')

async function copy(text: string, title: string) {
	await navigator.clipboard.writeText(text)
	toast.add({ title, color: 'success', icon: 'i-lucide-check' })
}
</script>
