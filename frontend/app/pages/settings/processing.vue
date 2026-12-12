<template>
	<section class="space-y-4">
		<AppSectionHeader :title="t('processing.title')" :description="t('processing.intro')" docs="/self-hosting/processing" />

		<UAlert
			v-if="error"
			color="error"
			variant="subtle"
			icon="i-lucide-circle-alert"
			:title="t('processing.loadError')"
			:description="problemMessage(error)"
			:actions="[{ label: t('common.retry'), color: 'neutral', variant: 'outline', loading: status === 'pending', onClick: () => refresh() }]"
			data-testid="processing-error"
		/>
		<ul v-else-if="processors" class="divide-y divide-default border border-default rounded-md" data-testid="processor-list">
			<li v-for="p in processors" :key="p.id" class="flex items-start gap-4 px-4 py-3" :data-testid="`processor-${p.id}`">
				<div class="min-w-0 flex-1 space-y-0.5">
					<p class="font-medium text-highlighted">
						{{ processorName(p) }}
					</p>
					<p class="text-sm text-muted">
						{{ processorDescription(p) }}
					</p>
					<p class="text-meta text-muted" data-testid="processor-limit">
						{{ limitLabel(p) }}
						<span v-if="!p.enabledByDefault"> · {{ t('processing.offByDefault') }}</span>
					</p>
					<p v-if="p.connectionChoice && !p.connected" class="flex items-center gap-1.5 text-meta text-warning" data-testid="processor-needs-connection">
						<UIcon name="i-lucide-plug-zap" class="size-3.5 shrink-0" />
						<span>{{ t('processing.chooseConnection', { kind: p.needs }) }}</span>
					</p>
					<p v-else-if="p.needs && !p.connected" class="flex items-center gap-1.5 text-meta text-warning" data-testid="processor-needs-connection">
						<UIcon name="i-lucide-plug-zap" class="size-3.5 shrink-0" />
						<span>{{ t('processing.needsConnection', { kind: p.needs }) }}</span>
						<NuxtLink to="/automations/connections" class="underline hover:text-highlighted">{{ t('processing.addConnection') }}</NuxtLink>
					</p>
					<p v-if="statusOf(p)" class="text-meta text-muted tabular-nums" data-testid="processor-status">
						{{ statusLabel(statusOf(p)!) }}
					</p>
					<p v-if="statusOf(p)?.pending.length" class="flex items-center gap-1.5 text-meta text-muted" data-testid="processor-pending">
						<UIcon name="i-lucide-loader-circle" class="size-3.5 animate-spin" />
						{{ statusOf(p)!.pending.map(a => t(`processing.pending.${actionKey(a)}`)).join(' · ') }}
					</p>
					<TranscriptionProcessingSettings
						v-if="p.id === transcriptionProcessor"
						:processor-id="p.id"
						:connection-id="p.connectionId"
						class="pt-2"
						@changed="changed"
					/>
					<div v-else-if="p.connectionChoice && p.needsKey" class="max-w-sm pt-2">
						<ConnectionsConnectionSelect
							:model-value="p.connectionId ?? undefined"
							:capability="p.needsKey.split('@')[0]!"
							:version="Number(p.needsKey.split('@')[1] ?? 1)"
							size="sm"
							:disabled="!!pending[p.id]"
							@update:model-value="id => choose(p, id)"
						/>
					</div>
				</div>
				<div class="flex items-center gap-2 shrink-0">
					<USwitch
						:model-value="p.enabled"
						:loading="!!pending[p.id]"
						:disabled="!!pending[p.id]"
						:aria-label="t('processing.runAutomatically', { name: processorName(p) })"
						data-testid="processor-enabled"
						@update:model-value="value => toggle(p, value)"
					/>
					<UDropdownMenu :items="menu(p)" :content="{ align: 'end' }">
						<AppIconButton icon="i-lucide-ellipsis" size="sm" :disabled="!!pending[p.id]" :label="t('processing.actionsFor', { name: processorName(p) })" data-testid="processor-menu" />
					</UDropdownMenu>
				</div>
			</li>
		</ul>

		<AppConfirmDialog
			v-model:open="offOpen"
			:title="turningOff ? t('processing.turnOffTitle', { name: processorName(turningOff) }) : ''"
			:confirm-label="t('processing.turnOff')"
			:busy="!!turningOff && !!pending[turningOff.id]"
			color="primary"
			confirm-testid="processor-turn-off"
			@confirm="confirmOff"
		>
			<div class="space-y-3">
				<p class="text-sm text-muted">
					{{ t('processing.turnOffHelp') }}
				</p>
				<UCheckbox
					v-model="removeOutput"
					:label="t('processing.alsoDelete', { n: statusOf(turningOff)?.outputFiles ?? 0, size: formatBytes(statusOf(turningOff)?.outputBytes ?? 0) }, statusOf(turningOff)?.outputFiles ?? 0)"
					data-testid="processor-also-delete"
				/>
			</div>
		</AppConfirmDialog>

		<AppConfirmDialog
			v-model:open="deleteOpen"
			:title="deletingOutput ? t('processing.deleteTitle', { name: processorName(deletingOutput) }) : ''"
			:confirm-label="t('processing.deleteConfirm')"
			:busy="!!deletingOutput && !!pending[deletingOutput.id]"
			confirm-testid="processor-delete-confirm"
			@confirm="confirmDelete"
		>
			<p class="text-sm text-muted">
				{{ t('processing.deleteHelp', { n: statusOf(deletingOutput)?.outputFiles ?? 0, size: formatBytes(statusOf(deletingOutput)?.outputBytes ?? 0) }, statusOf(deletingOutput)?.outputFiles ?? 0) }}
			</p>
		</AppConfirmDialog>

		<UModal v-model:open="limitOpen" :title="editing ? t('processing.limitTitle', { name: processorName(editing) }) : ''">
			<template #body>
				<form id="processor-limit-form" class="space-y-3" @submit.prevent="saveLimit">
					<p class="text-sm text-muted">
						{{ t('processing.limitHelp') }}
					</p>
					<UCheckbox v-model="unlimited" :label="editing?.maxInputLimit ? t('processing.useProcessorLimit', { size: formatBytes(editing.maxInputLimit) }) : t('processing.noLimit')" data-testid="processor-unlimited" />
					<UFormField v-if="!unlimited" :label="t('processing.limitLabel')" :error="limitError ?? undefined">
						<UInputNumber v-model="limitMiB" :min="minMiB" :max="maxMiB" :step="1" :format-options="{ maximumFractionDigits: 6 }" class="w-48" data-testid="processor-limit-input" />
					</UFormField>
				</form>
			</template>
			<template #footer>
				<div class="flex w-full justify-end gap-2">
					<UButton color="neutral" variant="ghost" @click="limitOpen = false">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" form="processor-limit-form" :loading="!!editing && !!pending[editing.id]" :disabled="!!editing && !!pending[editing.id]" data-testid="processor-limit-save">
						{{ t('common.save') }}
					</UButton>
				</div>
			</template>
		</UModal>
	</section>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'
import type { ProcessorSettingsItem, ProcessorStatus } from '~/api/generated'

definePageMeta({ admin: true })

const transcriptionProcessor = 'avenvail.transcription.transcribe'

const { t, te } = useI18n()
const showError = useErrorToast()
const { data: processors, error, status, refresh } = await useAsyncData('processor-settings', () => Api.listProcessorSettings().then(r => r.data))

const { data: statuses, refresh: refreshStatus } = useLazyAsyncData('processor-status', () => Api.getProcessorStatus().then(r => r.data))

const pending = ref<Record<string, boolean>>({})
const offOpen = ref(false)
const turningOff = ref<ProcessorSettingsItem | null>(null)
const removeOutput = ref(false)
const deleteOpen = ref(false)
const deletingOutput = ref<ProcessorSettingsItem | null>(null)
const busyStatus = computed(() => statuses.value?.some(s => s.waiting > 0 || s.pending.length > 0) ?? false)
let poll: ReturnType<typeof setInterval> | undefined
// Uploads and actions started elsewhere show up within the slower interval; busy processors update faster.
watch(busyStatus, (busy) => {
	clearInterval(poll)
	poll = setInterval(() => {
		if (document.visibilityState === 'visible') void refreshStatus()
	}, busy ? 5000 : 30000)
}, { immediate: true })
onBeforeUnmount(() => clearInterval(poll))
const editing = ref<ProcessorSettingsItem | null>(null)
const limitOpen = ref(false)
const unlimited = ref(true)
const limitMiB = ref<number | undefined>(undefined)
const original = ref<{ mib: number, bytes: number } | null>(null)
const limitError = ref<string | null>(null)
const mib = 1024 * 1024
const maxMiB = computed(() => editing.value?.maxInputLimit ? toMiB(editing.value.maxInputLimit) : undefined)

const minMiB = 1e-6

function toMiB(bytes: number) {
	return Math.round(bytes / mib * 1e6) / 1e6
}

function key(p: ProcessorSettingsItem, field: 'name' | 'description') {
	return `processing.processors.${p.id.replace(/[.-]/g, '_')}.${field}`
}

function processorName(p: ProcessorSettingsItem) {
	return te(key(p, 'name')) ? t(key(p, 'name')) : p.name
}

function processorDescription(p: ProcessorSettingsItem) {
	return te(key(p, 'description')) ? t(key(p, 'description')) : p.description
}

function customLimit(p: ProcessorSettingsItem) {
	return p.maxInputBytes != null && p.maxInputBytes !== p.maxInputLimit ? p.maxInputBytes : null
}

function limitLabel(p: ProcessorSettingsItem) {
	return p.maxInputBytes == null ? t('processing.anySize') : t('processing.upTo', { size: formatBytes(p.maxInputBytes) })
}

function statusOf(p: ProcessorSettingsItem | null) {
	return p ? statuses.value?.find(s => s.id === p.id) ?? null : null
}

function actionKey(action: string) {
	return action.replace(/-(\w)/g, (_, c: string) => c.toUpperCase())
}

function statusLabel(s: ProcessorStatus) {
	const parts = [t('processing.status.succeeded', { n: s.succeeded }, s.succeeded)]
	if (s.waiting) parts.push(t('processing.status.waiting', { n: s.waiting }, s.waiting))
	if (s.failed) parts.push(t('processing.status.failed', { n: s.failed }, s.failed))
	if (s.skipped) parts.push(t('processing.status.skipped', { n: s.skipped }, s.skipped))
	if (s.waitingForConnection) parts.push(t('processing.status.waitingForConnection', { n: s.waitingForConnection }, s.waitingForConnection))
	if (s.needsSetup) parts.push(t('processing.status.needsSetup', { n: s.needsSetup }, s.needsSetup))
	if (s.unknownDuration) parts.push(t('processing.status.unknownDuration', { n: s.unknownDuration }, s.unknownDuration))
	if (s.outputBytes) parts.push(formatBytes(s.outputBytes))
	return parts.join(' · ')
}

function menu(p: ProcessorSettingsItem): DropdownMenuItem[][] {
	const s = statusOf(p)
	const running = (action: ProcessorStatus['pending'][number]) => s?.pending.includes(action) ?? false
	return [
		[{ label: t('processing.changeLimit'), icon: 'i-lucide-ruler', onSelect: () => openLimit(p) }],
		[
			...(s?.failed ? [{ label: t('processing.retryFailed', { n: s.failed }, s.failed), icon: 'i-lucide-rotate-cw', disabled: running('retry-failed'), onSelect: () => start(p, 'retry-failed') }] : []),
			{ label: t('processing.regenerate'), icon: 'i-lucide-refresh-cw', disabled: running('regenerate'), onSelect: () => start(p, 'regenerate') },
			...(s?.outputFiles ? [{ label: t('processing.deleteOutput', { size: formatBytes(s.outputBytes) }), icon: 'i-lucide-trash-2', color: 'error' as const, disabled: running('remove-output'), onSelect: () => openDelete(p) }] : []),
		],
		...(p.customized ? [[{ label: t('processing.restoreDefaults'), icon: 'i-lucide-rotate-ccw', onSelect: () => reset(p) }]] : []),
	]
}

function toggle(p: ProcessorSettingsItem, enabled: boolean) {
	if (!enabled && statusOf(p)?.outputFiles) {
		turningOff.value = p
		removeOutput.value = false
		offOpen.value = true
		return
	}
	void save(p, { enabled, maxInputBytes: customLimit(p) })
}

async function confirmOff() {
	const p = turningOff.value
	if (!p) return
	const remove = removeOutput.value
	if (!await save(p, { enabled: false, maxInputBytes: customLimit(p) })) return
	offOpen.value = false
	if (remove) await start(p, 'remove-output')
}

function openDelete(p: ProcessorSettingsItem) {
	deletingOutput.value = p
	deleteOpen.value = true
}

async function confirmDelete() {
	const p = deletingOutput.value
	if (!p) return
	if (await start(p, 'remove-output')) deleteOpen.value = false
}

async function start(p: ProcessorSettingsItem, action: ProcessorStatus['pending'][number]) {
	if (pending.value[p.id]) return false
	pending.value[p.id] = true
	try {
		const { data } = await Api.startProcessorAction({ path: { id: p.id, action } })
		statuses.value = statuses.value?.map(s => s.id === data.id ? data : s)
		return true
	}
	catch (e) {
		showError(t('processing.actionError'), e)
		return false
	}
	finally {
		delete pending.value[p.id]
	}
}

function replace(item: ProcessorSettingsItem) {
	processors.value = processors.value?.map(p => p.id === item.id ? item : p)
}

async function save(p: ProcessorSettingsItem, body: { enabled: boolean, maxInputBytes: number | null }) {
	if (pending.value[p.id]) return false
	pending.value[p.id] = true
	try {
		const { data } = await Api.updateProcessorSettings({ path: { id: p.id }, body })
		replace(data)
		void refreshStatus()
		return true
	}
	catch (e) {
		showError(t('processing.saveError'), e)
		return false
	}
	finally {
		delete pending.value[p.id]
	}
}

async function changed() {
	await refresh()
	void refreshStatus()
}

async function choose(p: ProcessorSettingsItem, connectionId: string | undefined) {
	if (pending.value[p.id]) return
	pending.value[p.id] = true
	try {
		const { data } = await Api.chooseProcessorConnection({ path: { id: p.id }, body: { connectionId: connectionId ?? null } })
		replace(data)
		void refreshStatus()
	}
	catch (e) {
		showError(t('processing.saveError'), e)
	}
	finally {
		delete pending.value[p.id]
	}
}

async function reset(p: ProcessorSettingsItem) {
	if (pending.value[p.id]) return
	pending.value[p.id] = true
	try {
		const { data } = await Api.resetProcessorSettings({ path: { id: p.id } })
		replace(data)
		void refreshStatus()
	}
	catch (e) {
		showError(t('processing.saveError'), e)
	}
	finally {
		delete pending.value[p.id]
	}
}

function openLimit(p: ProcessorSettingsItem) {
	editing.value = p
	const custom = customLimit(p)
	unlimited.value = custom == null
	original.value = custom == null ? null : { mib: toMiB(custom), bytes: custom }
	limitMiB.value = original.value?.mib
	limitError.value = null
	limitOpen.value = true
}

async function saveLimit() {
	const p = editing.value
	if (!p) return
	if (!unlimited.value && !limitMiB.value) {
		limitError.value = t('processing.limitRequired')
		return
	}
	const chosen = limitMiB.value!
	const maxInputBytes = unlimited.value ? null : chosen === original.value?.mib ? original.value.bytes : Math.min(Math.max(1, Math.round(chosen * mib)), p.maxInputLimit ?? Number.MAX_SAFE_INTEGER)
	if (await save(p, { enabled: p.enabled, maxInputBytes })) limitOpen.value = false
}
</script>
