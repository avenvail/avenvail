<template>
	<div class="space-y-4">
		<UFormField :label="label" name="storage">
			<URadioGroup v-model="model.type" :items="typeItems" variant="card" orientation="horizontal" :ui="{ fieldset: 'grid sm:grid-cols-2 gap-2' }" />
		</UFormField>
		<div v-if="model.type === 'local'" class="grid sm:grid-cols-2 gap-4">
			<UFormField :label="t('imports.rootLabel')" name="storageRoot">
				<USelect v-model="model.root" :items="rootItems" class="w-full" />
			</UFormField>
			<UFormField :label="t('imports.storage.localPathLabel')" :help="t('imports.pathHelp')" name="localPath">
				<UInput v-model="model.path" :placeholder="pathPlaceholder" class="w-full font-mono" autocomplete="off" spellcheck="false" data-testid="storage-path" />
			</UFormField>
		</div>
		<div v-else class="grid sm:grid-cols-2 gap-4">
			<UFormField :label="t('imports.storage.endpointLabel')" name="endpoint" class="sm:col-span-2" required>
				<UInput v-model="model.endpoint" placeholder="https://<account>.r2.cloudflarestorage.com" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.storage.bucketLabel')" name="bucket" required>
				<UInput v-model="model.bucket" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.storage.regionLabel')" name="region">
				<UInput v-model="model.region" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.storage.prefixLabel')" :help="prefixHelp" name="prefix">
				<UInput v-model="model.prefix" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField name="pathStyle" class="self-end">
				<USwitch v-model="model.forcePathStyle" :label="t('imports.storage.pathStyleLabel')" />
			</UFormField>
			<UFormField :label="t('imports.storage.accessKeyLabel')" name="accessKey" required>
				<UInput v-model="model.accessKey" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.storage.secretKeyLabel')" name="secretKey" required>
				<UInput v-model="model.secretKey" type="password" class="w-full font-mono" autocomplete="new-password" />
			</UFormField>
			<p class="sm:col-span-2 text-meta text-muted">
				{{ t('imports.storage.keysHelp') }}
			</p>
		</div>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{
	roots: string[]
	label: string
	localHelp: string
	pathPlaceholder: string
	prefixHelp: string
}>()
const model = defineModel<ImportStorage>({ required: true })
const { t } = useI18n()

const typeItems = computed(() => [
	{ value: 'local', label: t('imports.storage.local'), description: props.localHelp, disabled: props.roots.length === 0 },
	{ value: 's3', label: t('imports.storage.s3'), description: t('imports.storage.s3Help') },
])
const rootItems = computed(() => props.roots.map(r => ({ label: r, value: r })))
</script>
