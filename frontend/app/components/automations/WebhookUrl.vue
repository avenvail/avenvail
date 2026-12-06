<template>
	<div class="space-y-3" data-testid="webhook-url">
		<template v-if="hook.url.value">
			<UAlert color="warning" variant="subtle" icon="i-lucide-triangle-alert" :description="t('automations.webhook.shownOnce')" />
			<div class="flex gap-2">
				<UInput :model-value="hook.url.value" readonly class="flex-1 min-w-0" :ui="{ base: 'font-mono text-code' }" data-testid="webhook-url-value" @focus="($event.target as HTMLInputElement).select()" />
				<UButton icon="i-lucide-copy" color="neutral" variant="outline" :aria-label="t('automations.webhook.copy')" @click="copy(hook.url.value!, t('automations.webhook.copied'))" />
			</div>
			<UFormField :label="t('automations.webhook.curl')">
				<div class="flex gap-2">
					<pre class="flex-1 min-w-0 overflow-x-auto rounded-md bg-elevated px-3 py-2 text-code">{{ webhookCurl(hook.url.value) }}</pre>
					<UButton icon="i-lucide-copy" color="neutral" variant="outline" :aria-label="t('automations.webhook.copyCurl')" @click="copy(webhookCurl(hook.url.value!), t('automations.webhook.copied'))" />
				</div>
			</UFormField>
		</template>
		<template v-else-if="hook.status.value?.exists">
			<p class="text-sm text-muted">
				{{ t('automations.webhook.created', { time: formatDate(hook.status.value.createdAt) }) }}
				·
				{{ hook.status.value.lastUsedAt ? t('automations.webhook.lastUsed', { time: formatRelative(hook.status.value.lastUsedAt) }) : t('automations.webhook.neverUsed') }}
			</p>
		</template>
		<p v-else-if="hook.status.value" class="text-sm text-muted">
			{{ t('automations.webhook.none') }}
		</p>

		<p v-if="hook.status.value?.exists && !active" class="text-sm text-warning">
			{{ t('automations.webhook.inactive') }}
		</p>

		<p v-if="demo" class="text-sm text-muted" data-testid="demo-webhook-notice">
			{{ t('demo.webhookUnavailable') }}
		</p>
		<div v-else-if="hook.status.value && !readonly" class="flex flex-wrap gap-2">
			<UButton v-if="!hook.status.value.exists" icon="i-lucide-link" :loading="hook.busy.value" data-testid="webhook-create" @click="hook.create()">
				{{ t('automations.webhook.create') }}
			</UButton>
			<template v-else>
				<UButton icon="i-lucide-refresh-cw" color="neutral" variant="outline" size="sm" data-testid="webhook-replace" @click="replaceOpen = true">
					{{ t('automations.webhook.replace') }}
				</UButton>
				<UButton icon="i-lucide-trash-2" color="neutral" variant="ghost" size="sm" data-testid="webhook-delete" @click="deleteOpen = true">
					{{ t('automations.webhook.delete') }}
				</UButton>
			</template>
		</div>

		<AppConfirmDialog
			v-model:open="replaceOpen"
			:title="t('automations.webhook.replaceTitle')"
			:description="t('automations.webhook.replaceHelp')"
			:confirm-label="t('automations.webhook.replace')"
			:busy="hook.busy.value"
			confirm-testid="webhook-replace-confirm"
			@confirm="hook.create().then(() => { replaceOpen = false })"
		/>
		<AppConfirmDialog
			v-model:open="deleteOpen"
			:title="t('automations.webhook.deleteTitle')"
			:description="t('automations.webhook.deleteHelp')"
			:confirm-label="t('automations.webhook.delete')"
			:busy="hook.busy.value"
			confirm-testid="webhook-delete-confirm"
			@confirm="hook.remove().then(() => { deleteOpen = false })"
		/>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ workflowId: string, active: boolean, readonly?: boolean }>()
const { t } = useI18n()
const { demo } = useRuntimeConfig().public
const toast = useToast()
const hook = useWorkflowWebhook(() => props.workflowId)
const replaceOpen = ref(false)
const deleteOpen = ref(false)

async function copy(text: string, title: string) {
	await navigator.clipboard.writeText(text)
	toast.add({ title, color: 'success', icon: 'i-lucide-check' })
}
</script>
