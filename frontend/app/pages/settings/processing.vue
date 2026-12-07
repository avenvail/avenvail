<template>
	<section class="space-y-4">
		<AppSectionHeader :title="t('processing.title')" :description="t('processing.intro')" />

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
				</div>
				<div class="flex items-center gap-2 shrink-0">
					<USwitch
						:model-value="p.enabled"
						:loading="!!pending[p.id]"
						:disabled="!!pending[p.id]"
						:aria-label="t('processing.runAutomatically', { name: processorName(p) })"
						data-testid="processor-enabled"
						@update:model-value="value => save(p, { enabled: value, maxInputBytes: customLimit(p) })"
					/>
					<UDropdownMenu :items="menu(p)" :content="{ align: 'end' }">
						<AppIconButton icon="i-lucide-ellipsis" size="sm" :disabled="!!pending[p.id]" :label="t('processing.actionsFor', { name: processorName(p) })" data-testid="processor-menu" />
					</UDropdownMenu>
				</div>
			</li>
		</ul>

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
import type { ProcessorSettingsItem } from '~/api/generated'

definePageMeta({ admin: true })

const { t, te } = useI18n()
const showError = useErrorToast()
const { data: processors, error, status, refresh } = await useAsyncData('processor-settings', () => Api.listProcessorSettings().then(r => r.data))

const pending = ref<Record<string, boolean>>({})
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

function menu(p: ProcessorSettingsItem): DropdownMenuItem[][] {
	return [
		[{ label: t('processing.changeLimit'), icon: 'i-lucide-ruler', onSelect: () => openLimit(p) }],
		...(p.customized ? [[{ label: t('processing.restoreDefaults'), icon: 'i-lucide-rotate-ccw', onSelect: () => reset(p) }]] : []),
	]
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

async function reset(p: ProcessorSettingsItem) {
	if (pending.value[p.id]) return
	pending.value[p.id] = true
	try {
		const { data } = await Api.resetProcessorSettings({ path: { id: p.id } })
		replace(data)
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
