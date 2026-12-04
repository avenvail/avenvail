<template>
	<div class="space-y-1" data-testid="ocr-languages">
		<template v-if="automatic">
			<p v-if="!codes.length" class="text-meta text-muted">
				{{ t('automations.ocr.languagesAutomatic') }}
			</p>
			<template v-else>
				<UInput :id="id" :model-value="codes.join('+')" disabled class="w-full" />
				<div class="flex items-start justify-between gap-2">
					<p class="text-meta text-error">
						{{ t('automations.ocr.languagesIgnored') }}
					</p>
					<UButton v-if="!ctx?.readonly" size="xs" variant="link" :label="t('automations.ocr.languagesClear')" @click="model = undefined" />
				</div>
			</template>
		</template>
		<USelectMenu
			v-else-if="data"
			:id="id"
			v-model="codes"
			:items="items"
			value-key="value"
			multiple
			:placeholder="placeholder"
			:disabled="ctx?.readonly"
			class="w-full"
		/>
		<UInput
			v-else
			:id="id"
			:model-value="codes.join('+')"
			:placeholder="t('automations.ocr.languagesConnectionDefault')"
			:disabled="ctx?.readonly"
			:loading="status === 'pending'"
			class="w-full"
			@update:model-value="(v: string | number) => { model = String(v).trim() || undefined }"
		/>
		<p v-if="error" class="text-meta text-warning">
			{{ t('automations.ocr.languagesUnavailable') }}
		</p>
		<p v-else-if="missing.length" class="text-meta text-error">
			{{ t('automations.ocr.languagesMissing', { languages: missing.join(', ') }) }}
		</p>
	</div>
</template>

<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'
import * as Api from '~/api/generated'

const props = defineProps<{ id?: string, siblings: Record<string, unknown> }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext> | null>('workflow-field', null)
const { t } = useI18n()

const connections = useConnections()
if (!connections.loaded.value) connections.refresh().catch(() => {})

const connectionId = computed(() => (props.siblings.connection as { id?: string } | undefined)?.id)
const automatic = computed(() => {
	const connection = connectionId.value ? connections.byId.value.get(connectionId.value) : undefined
	return !!connection && !connection.features['ocr@1']?.includes('languages')
})
const { data, status, error } = useAsyncData(
	() => `ocr-languages-${connectionId.value ?? 'none'}`,
	() => connectionId.value && !automatic.value ? Api.listOcrLanguages({ path: { id: connectionId.value } }).then(r => r.data) : Promise.resolve(null),
	{ watch: [connectionId, automatic], server: false },
)

const codes = computed({
	get: () => typeof model.value === 'string' && model.value ? model.value.split(/[+,]/).map(c => c.trim()).filter(Boolean) : [],
	set: (v: string[]) => { model.value = v.length ? v.join('+') : undefined },
})
const items = computed(() => {
	const listed = data.value?.languages ?? []
	const known = new Set(listed.map(l => l.code))
	return [
		...listed.map(l => ({ label: l.name === l.code ? l.code : `${l.name} (${l.code})`, value: l.code })),
		...codes.value.filter(c => !known.has(c)).map(c => ({ label: c, value: c })),
	]
})
const placeholder = computed(() => data.value?.defaultLanguages.length
	? t('automations.ocr.languagesDefault', { languages: data.value.defaultLanguages.join(' + ') })
	: t('automations.ocr.languagesConnectionDefault'))
const missing = computed(() => data.value ? codes.value.filter(c => !data.value!.languages.some(l => l.code === c)) : [])
</script>
