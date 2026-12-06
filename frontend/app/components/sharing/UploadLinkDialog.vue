<template>
	<UModal v-model:open="open" :title="created ? t('uploadRequests.createdTitle') : t('uploadRequests.newTitle')" :description="created ? created.title : t('uploadRequests.newDescription')" :ui="{ content: 'sm:max-w-140', description: 'truncate' }">
		<template #body>
			<div v-if="created" class="space-y-4" data-testid="upload-link-created">
				<div class="flex items-start gap-3">
					<UIcon name="i-lucide-circle-check" class="size-5 shrink-0 text-success mt-0.5" />
					<p class="text-muted">
						{{ t('uploadRequests.createdHelp') }}
					</p>
				</div>
				<UInput :model-value="created.url" readonly :aria-label="t('uploadRequests.linkLabel')" class="w-full" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
				<div class="flex flex-wrap gap-2">
					<UButton icon="i-lucide-copy" @click="copy(created.url)">
						{{ t('fileDetail.copyLink') }}
					</UButton>
					<UButton icon="i-lucide-external-link" color="neutral" variant="outline" :to="created.url" target="_blank">
						{{ t('uploadRequests.openPage') }}
					</UButton>
				</div>
			</div>
			<form v-else id="upload-link-form" class="space-y-5" @submit.prevent="submit">
				<UFormField :label="t('uploadRequests.titleLabel')" :description="t('uploadRequests.titleHelp')" name="title" required :error="formError === 'titleRequired' ? t('uploadRequests.titleRequired') : undefined">
					<UInput v-model="form.title" class="w-full" :maxlength="200" :placeholder="t('uploadRequests.titlePlaceholder')" autofocus />
				</UFormField>
				<UFormField :label="t('uploadRequests.messageLabel')" :hint="t('uploadRequests.optional')" name="message">
					<UTextarea v-model="form.message" class="w-full" :rows="3" :maxlength="2000" :placeholder="t('uploadRequests.messagePlaceholder')" />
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
				<UCollapsible v-model:open="restrictionsOpen" class="border-t border-default pt-2">
					<UButton
						color="neutral" variant="ghost" class="group px-0 w-full justify-between" trailing-icon="i-lucide-chevron-down"
						:ui="{ trailingIcon: 'transition-transform group-data-[state=open]:rotate-180' }" data-testid="upload-link-restrictions"
					>
						<span class="flex min-w-0 items-baseline gap-2">
							<span>{{ t('uploadRequests.restrictions') }}</span>
							<span class="truncate text-meta font-normal text-muted">{{ restrictionSummary }}</span>
						</span>
					</UButton>
					<template #content>
						<div class="space-y-5 pt-3">
							<UFormField :label="t('uploadRequests.maxFilesLabel')" name="maxFiles" :error="formError === 'filesInvalid' ? t('sharing.limitInvalid') : undefined">
								<UInputNumber v-model="form.maxFiles" :min="1" :max="10000" class="w-48" :placeholder="t('uploadRequests.unlimited')" data-testid="upload-link-max-files" />
							</UFormField>
							<UFormField :label="t('uploadRequests.maxSizeLabel')" name="maxSize" :error="formError === 'sizeInvalid' ? t('uploadRequests.sizeInvalid') : undefined">
								<UInputNumber
									v-model="form.maxSizeMiB" :min="0.1" :step="1" class="w-48" :placeholder="t('uploadRequests.serverDefault')"
									:format-options="{ style: 'unit', unit: 'megabyte', maximumFractionDigits: 1 }"
								/>
							</UFormField>
							<UFormField :label="t('uploadRequests.maxTotalLabel')" :description="t('uploadRequests.maxTotalHelp')" name="maxTotal" :error="formError === 'totalInvalid' ? t('uploadRequests.sizeInvalid') : undefined">
								<UInputNumber
									v-model="form.maxTotalMiB" :min="0.1" :step="1" class="w-48" :placeholder="t('uploadRequests.unlimited')"
									:format-options="{ style: 'unit', unit: 'megabyte', maximumFractionDigits: 1 }" data-testid="upload-link-max-total"
								/>
							</UFormField>
							<UFormField :label="t('uploadRequests.typesLabel')" name="fileTypes">
								<AppFileTypesInput v-model="form.fileTypes" :placeholder="t('uploadRequests.allTypes')" />
							</UFormField>
						</div>
					</template>
				</UCollapsible>
				<UAlert v-if="error" color="error" variant="subtle" :title="t('uploadRequests.createError')" :description="error" icon="i-lucide-circle-alert" />
			</form>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton v-if="created" color="neutral" variant="outline" @click="open = false">
					{{ t('common.done') }}
				</UButton>
				<template v-else>
					<UButton color="neutral" variant="ghost" @click="open = false">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" form="upload-link-form" :loading="creating">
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
const restrictionsOpen = ref(false)

const restrictionSummary = computed(() => {
	const f = form.value
	const parts = [
		f.maxFiles != null ? t('uploadRequests.summaryFiles', { n: f.maxFiles }, f.maxFiles) : null,
		f.maxSizeMiB ? t('uploadRequests.summarySize', { size: formatBytes(f.maxSizeMiB * 1024 * 1024) }) : null,
		f.maxTotalMiB ? t('uploadRequests.summaryTotal', { size: formatBytes(f.maxTotalMiB * 1024 * 1024) }) : null,
		f.fileTypes.length ? f.fileTypes.map(v => fileTypeLabel(t, v)).join(', ') : null,
	].filter(Boolean)
	return parts.length ? parts.join(' · ') : t('uploadRequests.noRestrictions')
})

watch(formError, (e) => {
	if (e === 'filesInvalid' || e === 'sizeInvalid' || e === 'totalInvalid') restrictionsOpen.value = true
})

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
	restrictionsOpen.value = false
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
