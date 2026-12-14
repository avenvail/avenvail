<template>
	<section class="flex flex-col gap-2" data-testid="file-attachments">
		<p v-if="attachments.length === 0" class="text-sm text-muted">
			{{ t('fileDetail.attachments.none') }}
		</p>
		<ul v-else class="-mx-2 flex flex-col">
			<li v-for="a in attachments" :key="a.id" class="flex items-center gap-2 rounded-md px-2 py-1.5 hover:bg-elevated/60">
				<UIcon :name="kindIcons[a.kind]" class="size-4 shrink-0 text-muted" />
				<button type="button" class="min-w-0 flex-1 text-start focus-visible:outline-2 focus-visible:outline-primary rounded" @click="view(a)">
					<span class="block truncate text-sm text-highlighted">{{ a.name }}</span>
					<span class="block truncate text-meta text-muted tabular-nums">
						{{ [formatBytes(a.size), source(a), formatDate(a.createdAt)].filter(Boolean).join(' · ') }}
					</span>
				</button>
				<AppIconButton icon="i-lucide-download" size="xs" :to="`${a.contentUrl}?download=1`" external :label="t('fileDetail.attachments.download', { name: a.name })" />
				<AppIconButton icon="i-lucide-trash-2" size="xs" color="error" :label="t('fileDetail.attachments.delete', { name: a.name })" @click="removing = a" />
			</li>
		</ul>

		<UModal v-model:open="viewOpen" :title="viewing?.name ?? ''" :description="viewing ? t(`fileDetail.attachments.kinds.${viewing.kind}`) : undefined" :ui="{ content: 'sm:max-w-2xl' }">
			<template #body>
				<UAlert v-if="contentError" color="error" variant="subtle" :title="contentError" />
				<pre v-else-if="content !== null" class="max-h-[60vh] overflow-auto text-code whitespace-pre-wrap break-words" data-testid="attachment-content">{{ content }}</pre>
				<div v-else class="py-6 grid place-items-center">
					<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin text-muted" />
				</div>
			</template>
			<template #footer>
				<div class="flex w-full justify-end gap-2">
					<UButton v-if="viewing" color="neutral" variant="ghost" icon="i-lucide-download" :to="`${viewing.contentUrl}?download=1`" external>
						{{ t('fileDetail.download') }}
					</UButton>
					<UButton color="neutral" variant="outline" icon="i-lucide-copy" :disabled="content === null" @click="copyText">
						{{ t('fileDetail.attachments.copy') }}
					</UButton>
				</div>
			</template>
		</UModal>

		<AppConfirmDialog
			v-model:open="removeOpen"
			:title="removing ? t('fileDetail.attachments.deleteTitle', { name: removing.name }) : ''"
			:confirm-label="t('common.delete')"
			:busy="busy"
			@confirm="remove"
		>
			<p class="text-sm text-muted">
				{{ t('fileDetail.attachments.deleteHelp') }}
			</p>
		</AppConfirmDialog>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ file: FileDetail, setAttachments: (fileId: string, attachments: FileDetail['attachments']) => void }>()
const attachments = computed(() => userAttachments(props.file.attachments))

const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()

const viewing = ref<AttachmentItem | null>(null)
const viewOpen = computed({
	get: () => !!viewing.value,
	set: (v) => { if (!v) viewing.value = null },
})
const content = ref<string | null>(null)
const contentError = ref<string | null>(null)

async function view(attachment: AttachmentItem) {
	viewing.value = attachment
	content.value = null
	contentError.value = null
	try {
		const { data } = await Api.getAttachmentContent({ path: { fileId: props.file.id, id: attachment.id }, parseAs: 'text' })
		const text = data as unknown as string
		if (viewing.value?.id !== attachment.id) return
		content.value = attachment.kind === 'json' ? prettyJson(text) : text
	}
	catch (e) {
		contentError.value = problemMessage(e)
	}
}

function prettyJson(text: string) {
	try {
		return JSON.stringify(JSON.parse(text), null, 2)
	}
	catch {
		return text
	}
}

async function copyText() {
	if (content.value === null) return
	try {
		await navigator.clipboard.writeText(content.value)
		toast.add({ title: t('fileDetail.attachments.copied'), color: 'success', icon: 'i-lucide-check' })
	}
	catch {
		notifyError(t('fileDetail.copyError'))
	}
}

const removing = ref<AttachmentItem | null>(null)
const removeOpen = computed({
	get: () => !!removing.value,
	set: (v) => { if (!v) removing.value = null },
})
const busy = ref(false)

async function remove() {
	const attachment = removing.value
	if (!attachment) return
	const file = props.file
	busy.value = true
	try {
		await Api.deleteAttachment({ path: { fileId: file.id, id: attachment.id } })
		props.setAttachments(file.id, file.attachments.filter(a => a.id !== attachment.id))
		removing.value = null
		if (viewing.value?.id === attachment.id) viewing.value = null
	}
	catch (e) {
		notifyError(t('fileDetail.attachments.deleteError'), e)
	}
	finally {
		busy.value = false
	}
}

const kindIcons: Record<AttachmentKind, string> = {
	text: 'i-lucide-file-text',
	markdown: 'i-lucide-file-type',
	json: 'i-lucide-file-json',
}

function source(attachment: AttachmentItem) {
	const p = attachment.provenance
	if (p.source === 'workflow') return p.workflowName ?? t('fileDetail.fields.deletedWorkflow')
	if (p.source === 'processor') return t('fileDetail.attachments.processor')
	if (p.source === 'assistant') return t('fileDetail.attachments.assistant')
	return p.source === 'api' ? t('fileDetail.attachments.api') : ''
}
</script>
