<template>
	<div class="space-y-6" data-testid="zipline-form">
		<UFormField :label="t('imports.zipline.exportLabel')" :help="t('imports.zipline.exportHelp')" name="export" required>
			<UFileUpload
				v-model="file"
				accept="application/json,.json"
				:label="t('imports.zipline.exportDrop')"
				icon="i-lucide-file-json"
				layout="list"
				class="w-full"
				data-testid="zipline-export"
			/>
		</UFormField>
		<p v-if="reading" class="flex items-center gap-2 text-muted">
			<UIcon name="i-lucide-loader" class="size-4 animate-spin" />
			{{ t('imports.zipline.reading') }}
		</p>
		<UAlert v-if="readError" color="error" variant="subtle" icon="i-lucide-circle-alert" :description="readError" data-testid="zipline-export-error" />

		<template v-if="summary">
			<UAlert color="neutral" variant="subtle" icon="i-lucide-file-check" :description="t('imports.zipline.exportRead', { version: summary.version, users: summary.users.length }, summary.users.length)" />

			<UFormField :label="t('imports.zipline.userLabel')" :help="t('imports.zipline.userHelp')" name="ziplineUser" required>
				<USelect v-model="userId" :items="userItems" class="w-full" data-testid="zipline-user" />
			</UFormField>

			<ImportsStorageFields
				v-model="storage"
				:roots="roots"
				:label="t('imports.zipline.storageLabel')"
				:local-help="t('imports.zipline.storageLocalHelp')"
				:path-placeholder="t('imports.zipline.localPathPlaceholder')"
				:prefix-help="t('imports.zipline.prefixHelp')"
			/>

			<UFormField :label="t('imports.visibility.label')" name="visibility">
				<URadioGroup v-model="visibility" :items="visibilityItems" variant="card" data-testid="zipline-visibility" />
			</UFormField>
			<UAlert color="neutral" variant="subtle" icon="i-lucide-lock" :description="t('imports.zipline.privateNote')" />

			<template v-if="visibility === 'links'">
				<UFormField :label="t('imports.visibility.hostnamesLabel')" :help="t('imports.zipline.hostnamesHelp')" name="hostnames" required>
					<UInputTags v-model="hostnames" :placeholder="t('imports.visibility.hostnamesPlaceholder')" class="w-full" data-testid="zipline-hostnames" />
				</UFormField>
				<div class="grid sm:grid-cols-2 gap-4">
					<UFormField :label="t('imports.zipline.filesRouteLabel')" name="filesRoute">
						<UInput v-model="filesRoute" class="w-full font-mono" autocomplete="off" spellcheck="false" />
					</UFormField>
					<UFormField :label="t('imports.zipline.urlsRouteLabel')" name="urlsRoute">
						<UInput v-model="urlsRoute" class="w-full font-mono" autocomplete="off" spellcheck="false" />
					</UFormField>
				</div>
				<USwitch v-model="extensionless" :label="t('imports.zipline.extensionlessLabel')" />
				<UCheckbox v-model="shortUrls" :label="t('imports.zipline.shortUrlsLabel')" :description="t('imports.zipline.shortUrlsHelp')" />
			</template>
			<UCheckbox v-model="importViews" :label="t('imports.zipline.viewsLabel')" :description="t('imports.zipline.viewsHelp')" />
		</template>
	</div>
</template>

<script setup lang="ts">
export interface ZiplineRequest {
	exportId: string
	userId: string
	storage: ImportStorage
	visibility: ImportVisibility
	hostnames: string[]
	filesRoute: string
	urlsRoute: string
	extensionless: boolean
	importViews: boolean
	shortUrls: boolean
}

const props = defineProps<{ roots: string[] }>()
const model = defineModel<ZiplineRequest | null>({ required: true })
const emit = defineEmits<{ user: [name: string] }>()
const { t } = useI18n()

const file = ref<File | null>(null)
const summary = ref<ZiplineExportSummary | null>(null)
const reading = ref(false)
const readError = ref<string | null>(null)

const storage = ref<ImportStorage>(newImportStorage(props.roots))
const userId = ref('')
const visibility = ref<ImportVisibility>('links')
const hostnames = ref<string[]>([])
const filesRoute = ref('/u')
const urlsRoute = ref('/go')
const extensionless = ref(false)
const importViews = ref(true)
const shortUrls = ref(true)

watch(file, async (value) => {
	summary.value = null
	readError.value = null
	if (!value) return
	reading.value = true
	try {
		const result = await api<ZiplineExportSummary>('/api/v1/imports/zipline/exports', {
			method: 'POST',
			body: value,
			headers: { 'Content-Type': 'application/json' },
		})
		summary.value = result
		userId.value = [...result.users].sort((a, b) => b.files - a.files)[0]?.id ?? ''
		hostnames.value = [...result.domains]
		filesRoute.value = result.filesRoute
		urlsRoute.value = result.urlsRoute
		extensionless.value = result.extensionless
	}
	catch (e) {
		readError.value = problemMessage(e)
	}
	finally {
		reading.value = false
	}
})

const userItems = computed(() => (summary.value?.users ?? []).map(u => ({
	value: u.id,
	label: t('imports.zipline.userItem', { name: u.username, files: u.files, size: formatBytes(u.bytes) }, u.files),
})))
const visibilityItems = computed(() => importVisibilityItems(t))

watchEffect(() => {
	const user = summary.value?.users.find(u => u.id === userId.value)
	if (user) emit('user', user.username)
	const storageRequest = importStorageRequest(storage.value)
	model.value = summary.value && user && storageRequest && (visibility.value !== 'links' || hostnames.value.length > 0)
		? {
				exportId: summary.value.exportId,
				userId: user.id,
				storage: storageRequest,
				visibility: visibility.value,
				hostnames: hostnames.value,
				filesRoute: filesRoute.value.trim(),
				urlsRoute: urlsRoute.value.trim(),
				extensionless: extensionless.value,
				importViews: importViews.value,
				shortUrls: visibility.value === 'links' && shortUrls.value,
			}
		: null
})
</script>
