<template>
	<div class="space-y-3" data-testid="transcription-models">
		<UAlert v-if="error" color="warning" variant="subtle" icon="i-lucide-triangle-alert" :title="t('transcription.models.listError', { reason: error })" />
		<p v-else-if="!list" class="text-sm text-muted">
			{{ t('transcription.models.loading') }}
		</p>
		<template v-else>
			<p class="text-sm text-muted">
				{{ list.canManage ? t('transcription.models.help') : t('transcription.models.helpMember') }}
			</p>
			<ul class="divide-y divide-default rounded-md border border-default">
				<li v-for="m in list.models" :key="m.id" class="flex flex-wrap items-center gap-x-4 gap-y-2 px-3 py-2.5" :data-testid="`transcription-model-${m.id}`">
					<div class="flex-1 min-w-48 space-y-0.5">
						<p class="text-sm text-highlighted flex items-center gap-2">
							{{ m.label }}
							<UBadge v-if="m.recommended" size="sm" color="neutral" variant="subtle" :label="t('transcription.models.recommended')" />
							<UBadge v-if="m.loaded" size="sm" color="success" variant="subtle" :label="t('transcription.models.loaded')" />
						</p>
						<p class="text-meta text-muted">
							{{ details(m) }}
						</p>
						<p v-if="m.connections.length" class="text-meta text-muted" data-testid="transcription-model-connections">
							{{ t('transcription.models.usedBy', { names: m.connections.map(c => c.owner ? `${c.name} (${c.owner})` : c.name).join(', ') }) }}
						</p>
						<p v-if="m.error" class="text-meta text-error">
							{{ m.error }}
						</p>
					</div>
					<div class="w-40 space-y-1" :data-testid="`transcription-model-status-${m.id}`">
						<p class="text-meta" :class="m.status === 'installed' ? 'text-success' : m.status === 'invalid' ? 'text-error' : 'text-muted'">
							{{ statusText(m) }}
						</p>
						<UProgress v-if="m.status === 'downloading' || m.status === 'verifying'" :model-value="m.progress === null ? null : Math.round(m.progress * 100)" size="xs" />
					</div>
					<div v-if="list.canManage" class="flex gap-1">
						<UButton
							v-if="m.status === 'available' || m.status === 'invalid'"
							size="sm"
							color="neutral"
							variant="outline"
							icon="i-lucide-download"
							:label="t('transcription.models.download')"
							:loading="busy === m.id"
							:data-testid="`transcription-model-download-${m.id}`"
							@click="download(m)"
						/>
						<UButton
							v-else-if="m.status === 'downloading'"
							size="sm"
							color="neutral"
							variant="ghost"
							:label="t('common.cancel')"
							:loading="busy === m.id"
							@click="cancel(m)"
						/>
						<UButton
							v-else-if="m.status === 'installed'"
							size="sm"
							color="error"
							variant="ghost"
							icon="i-lucide-trash-2"
							:label="t('transcription.models.remove')"
							:disabled="m.inUse"
							:title="m.inUse ? t('transcription.models.inUse') : undefined"
							:data-testid="`transcription-model-remove-${m.id}`"
							@click="removing = m"
						/>
					</div>
				</li>
			</ul>
			<div v-if="list.unknownFiles.length" class="text-meta text-muted" data-testid="transcription-unknown-files">
				<p>{{ t('transcription.models.unknownFiles') }}</p>
				<ul class="list-disc ps-5">
					<li v-for="f in list.unknownFiles" :key="f.name" class="font-mono">
						{{ f.name }} · {{ formatBytes(f.size) }}
					</li>
				</ul>
			</div>
			<div class="flex flex-wrap items-center gap-3 text-meta text-muted">
				<span v-if="list.freeBytes !== null">{{ t('transcription.models.free', { size: formatBytes(list.freeBytes) }) }}</span>
				<UButton
					v-if="list.canManage"
					size="xs"
					color="neutral"
					variant="ghost"
					icon="i-lucide-refresh-cw"
					:label="t('transcription.models.refresh')"
					:loading="busy === 'refresh'"
					data-testid="transcription-models-refresh"
					@click="refresh"
				/>
			</div>
		</template>

		<AppConfirmDialog
			:open="!!removing"
			:title="t('transcription.models.removeTitle', { model: removing?.label ?? '' })"
			:description="removing?.connections.length ? t('transcription.models.removeNeeded', { names: removing.connections.map(c => c.name).join(', ') }) : t('transcription.models.removeHelp')"
			:confirm-label="t('transcription.models.remove')"
			:busy="busy === removing?.id"
			confirm-testid="transcription-model-remove-confirm"
			@update:open="v => { if (!v) removing = null }"
			@confirm="remove"
		/>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ connectionId: string }>()

const { t } = useI18n()
const notifyError = useErrorToast()
const list = ref<Api.TranscriptionModelsResponse | null>(null)
const error = ref<string | null>(null)
const busy = ref<string | null>(null)
const removing = ref<Api.TranscriptionModelItem | null>(null)
let timer: ReturnType<typeof setTimeout> | undefined

const working = computed(() => !!list.value?.models.some(m => m.status === 'downloading' || m.status === 'verifying'))

async function load() {
	clearTimeout(timer)
	try {
		list.value = (await Api.listTranscriptionModels({ path: { id: props.connectionId } })).data
		error.value = null
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	if (working.value) timer = setTimeout(load, 2000)
}

onMounted(load)
onBeforeUnmount(() => clearTimeout(timer))

async function act(key: string, call: () => Promise<{ data: Api.TranscriptionModelsResponse }>, failure: string) {
	busy.value = key
	try {
		list.value = (await call()).data
		if (working.value) {
			clearTimeout(timer)
			timer = setTimeout(load, 2000)
		}
	}
	catch (e) {
		notifyError(failure, e)
	}
	finally {
		busy.value = null
	}
}

const path = (model: string) => ({ id: props.connectionId, model })

function download(m: Api.TranscriptionModelItem) {
	return act(m.id, () => Api.downloadTranscriptionModel({ path: path(m.id) }), t('transcription.models.downloadError', { model: m.label }))
}

function cancel(m: Api.TranscriptionModelItem) {
	return act(m.id, () => Api.cancelTranscriptionModelDownload({ path: path(m.id) }), t('transcription.models.cancelError', { model: m.label }))
}

function refresh() {
	return act('refresh', () => Api.refreshTranscriptionModels({ path: { id: props.connectionId } }), t('transcription.models.refreshError'))
}

async function remove() {
	const m = removing.value
	if (!m) return
	await act(m.id, () => Api.removeTranscriptionModel({ path: path(m.id), query: { force: true } }), t('transcription.models.removeError', { model: m.label }))
	removing.value = null
}

function details(m: Api.TranscriptionModelItem) {
	const parts = [m.description, formatBytes(m.size)]
	if (m.peakMemoryAmd64) parts.push(t('transcription.models.memory', { size: formatBytes(m.peakMemoryAmd64) }))
	if (!m.translate) parts.push(t('transcription.models.noTranslate'))
	return parts.filter(Boolean).join(' · ')
}

function statusText(m: Api.TranscriptionModelItem) {
	if (m.status === 'downloading' && m.downloadedBytes !== null) {
		return t('transcription.models.downloading', { done: formatBytes(m.downloadedBytes), total: formatBytes(m.size) })
	}
	return t(`transcription.models.status.${m.status}`)
}
</script>
