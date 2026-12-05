<template>
	<UModal v-model:open="open" :title="created ? t('uploadRequests.createdTitle') : t('uploadRequests.newTitle')" :description="created ? created.title : t('uploadRequests.newDescription')" :ui="{ description: 'truncate' }">
		<template #body>
			<div v-if="created" class="space-y-3">
				<div class="flex gap-2">
					<UInput :model-value="created.url" readonly :aria-label="t('uploadRequests.linkLabel')" class="flex-1" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
					<UButton icon="i-lucide-copy" color="neutral" variant="outline" @click="copy(created.url)">
						{{ t('fileDetail.copyLink') }}
					</UButton>
				</div>
				<p class="text-meta text-muted">
					{{ t('uploadRequests.createdHelp') }}
				</p>
			</div>
			<form v-else id="upload-link-form" class="space-y-5" @submit.prevent="submit">
				<UFormField :label="t('uploadRequests.titleLabel')" :description="t('uploadRequests.titleHelp')" name="title" required :error="formError === 'titleRequired' ? t('uploadRequests.titleRequired') : undefined">
					<UInput v-model="form.title" class="w-full" :maxlength="200" autofocus />
				</UFormField>
				<UFormField :label="t('uploadRequests.messageLabel')" :hint="t('uploadRequests.optional')" name="message">
					<UTextarea v-model="form.message" class="w-full" :rows="3" :maxlength="2000" />
				</UFormField>
				<UFormField :label="t('uploadRequests.folderLabel')" name="folder">
					<USelectMenu
						v-model="form.folderId" :items="folderItems" value-key="value" class="w-full" :search-input="{ placeholder: t('uploadRequests.folderSearch') }"
						:create-item="{ position: 'bottom', when: 'always' }" :loading="creatingFolder" data-testid="upload-link-folder" @create="createFolder"
					>
						<template #create-item-label="{ item }">
							{{ t('uploadRequests.createFolder', { name: item }) }}
						</template>
					</USelectMenu>
				</UFormField>
				<AppExpiryField
					v-model:hours="form.expiryHours" v-model:at="form.expiresAt" :label="t('uploadRequests.expiryLabel')" :presets="[24, 24 * 7, 24 * 30, 0]"
					:error="formError === 'expiryInvalid' ? t('expiry.invalid') : undefined"
				/>
				<UFormField name="maxFiles" :error="formError === 'filesInvalid' ? t('sharing.limitInvalid') : undefined">
					<UCheckbox v-model="form.limitFiles" :label="t('uploadRequests.limitFiles')" />
					<UInputNumber v-if="form.limitFiles" v-model="form.maxFiles" :min="1" :max="10000" class="mt-2 w-40" :aria-label="t('uploadRequests.maxFilesLabel')" />
				</UFormField>
				<UFormField name="maxSize" :error="formError === 'sizeInvalid' ? t('uploadRequests.sizeInvalid') : undefined">
					<UCheckbox v-model="form.limitSize" :label="t('uploadRequests.limitSize')" />
					<UInputNumber
						v-if="form.limitSize" v-model="form.maxSizeMiB" :min="0.1" :step="1" class="mt-2 w-40" :aria-label="t('uploadRequests.maxSizeLabel')"
						:format-options="{ style: 'unit', unit: 'megabyte', maximumFractionDigits: 1 }"
					/>
				</UFormField>
				<UFormField name="fileTypes" :error="formError === 'typesRequired' ? t('uploadRequests.typesRequired') : undefined">
					<UCheckbox v-model="form.limitTypes" :label="t('uploadRequests.limitTypes')" />
					<AppFileTypesInput v-if="form.limitTypes" v-model="form.fileTypes" class="mt-2" />
				</UFormField>
				<UAlert v-if="error" color="error" variant="subtle" :title="t('uploadRequests.createError')" :description="error" icon="i-lucide-circle-alert" />
			</form>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton v-if="created" @click="open = false">
					{{ t('common.done') }}
				</UButton>
				<template v-else>
					<UButton color="neutral" variant="ghost" @click="open = false">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" form="upload-link-form" icon="i-lucide-inbox" :loading="creating">
						{{ t('uploadRequests.create') }}
					</UButton>
				</template>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const emit = defineEmits<{ created: [link: UploadLink] }>()
const open = defineModel<boolean>('open', { default: false })

const { t } = useI18n()
const copy = useCopyLink()
const notifyError = useErrorToast()
const { folders, ensure, path, create } = useFolders()
const creatingFolder = ref(false)

const form = ref(uploadLinkForm())
const submitted = ref(false)
const formError = computed(() => submitted.value ? uploadLinkFormError(form.value) : null)
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<UploadLink | null>(null)

async function createFolder(text: string) {
	const name = text.trim()
	if (!name || creatingFolder.value) return
	creatingFolder.value = true
	try {
		const folder = await create(name, null)
		form.value.folderId = folder.id
	}
	catch (e) {
		notifyError(t('uploadRequests.createFolderError'), e)
	}
	finally {
		creatingFolder.value = false
	}
}

const folderItems = computed(() => [
	{ label: t('uploadRequests.libraryTop'), value: null as string | null },
	...folders.value
		.map(f => ({ label: path(f.id).map(p => p.name).join(' / '), value: f.id as string | null }))
		.sort((a, b) => a.label.localeCompare(b.label)),
])

watch(open, (v) => {
	if (!v) return
	form.value = uploadLinkForm()
	submitted.value = false
	error.value = null
	created.value = null
	ensure()
}, { immediate: true })

async function submit() {
	submitted.value = true
	if (formError.value) return
	creating.value = true
	error.value = null
	try {
		const { data: link } = await Api.createUploadLink({ body: uploadLinkBody(form.value) })
		created.value = link
		emit('created', link)
		await copy(link.url)
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		creating.value = false
	}
}
</script>
