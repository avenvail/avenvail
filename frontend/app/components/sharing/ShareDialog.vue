<template>
	<UModal v-model:open="open" :title="title" :description="file.name" :ui="{ description: 'truncate' }">
		<template #body>
			<div v-if="created" class="space-y-3">
				<div class="flex gap-2">
					<UInput :model-value="created.url" readonly :aria-label="t('sharing.linkLabel')" class="flex-1" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
					<UButton icon="i-lucide-copy" color="neutral" variant="outline" @click="copy(created.url)">
						{{ t('fileDetail.copyLink') }}
					</UButton>
				</div>
				<p class="text-meta text-muted">
					{{ created.expiresAt ? t('fileDetail.expiresOn', { date: formatDate(created.expiresAt) }) : t('sharing.noExpiry') }}
					<template v-if="created.hasPassword">
						· {{ t('sharing.passwordProtected') }}
					</template>
					<template v-if="created.maxDownloads != null">
						· {{ t('sharing.downloadLimit', { n: created.maxDownloads }, created.maxDownloads) }}
					</template>
				</p>
			</div>
			<form v-else id="share-form" class="space-y-5" @submit.prevent="submit">
				<div v-if="!share" class="flex gap-3 rounded-lg border border-default bg-muted p-3">
					<UIcon :name="accessStatus.shared.icon" class="size-5 shrink-0 text-muted mt-0.5" />
					<div class="space-y-1">
						<p class="font-medium text-highlighted">
							{{ t('sharing.anyoneTitle') }}
						</p>
						<p class="text-muted">
							{{ t('sharing.anyoneBody') }}
						</p>
					</div>
				</div>
				<UFormField v-if="!share" :label="t('fileDetail.expiryLabel')" name="expiry">
					<URadioGroup v-model="expiryHours" :items="expiryItems" />
				</UFormField>
				<UFormField name="password" :error="formError === 'passwordRequired' ? t('sharing.passwordRequired') : undefined">
					<UCheckbox v-model="form.requirePassword" :label="t('sharing.requirePassword')" :description="t('sharing.requirePasswordHelp')" />
					<UInput
						v-if="form.requirePassword" v-model="form.password" type="password" autocomplete="new-password" class="mt-2 w-full"
						:maxlength="200" :aria-label="t('sharing.passwordLabel')" :placeholder="share?.hasPassword ? t('sharing.keepPassword') : t('sharing.passwordLabel')"
					/>
				</UFormField>
				<UFormField name="maxDownloads" :error="formError === 'limitInvalid' ? t('sharing.limitInvalid') : undefined">
					<UCheckbox v-model="form.limitDownloads" :label="t('sharing.limitDownloads')" :description="t('sharing.limitDownloadsHelp')" />
					<UInputNumber
						v-if="form.limitDownloads" v-model="form.maxDownloads" :min="1" :max="1000000" class="mt-2 w-40"
						:aria-label="t('sharing.maxDownloadsLabel')"
					/>
				</UFormField>
				<UAlert v-if="error" color="error" variant="subtle" :title="share ? t('sharing.saveError') : t('fileDetail.createLinkError')" :description="error" icon="i-lucide-circle-alert" />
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
					<UButton type="submit" form="share-form" :icon="share ? undefined : 'i-lucide-link'" :loading="creating">
						{{ share ? t('common.save') : t('sharing.create') }}
					</UButton>
				</template>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ file: { id: string, name: string }, share?: Share | null }>()
const emit = defineEmits<{ created: [share: Share], saved: [share: Share] }>()
const open = defineModel<boolean>('open', { default: false })

const { t } = useI18n()
const copy = useCopyLink()

const expiryItems = computed(() => [
	{ label: t('fileDetail.expiry.never'), value: '0' },
	{ label: t('fileDetail.expiry.hour'), value: '1' },
	{ label: t('fileDetail.expiry.day'), value: '24' },
	{ label: t('fileDetail.expiry.week'), value: String(24 * 7) },
	{ label: t('fileDetail.expiry.month'), value: String(24 * 30) },
])
const expiryHours = ref('0')
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<Share | null>(null)
const form = ref(protectionForm())
const submitted = ref(false)
const formError = computed(() => submitted.value ? protectionFormError(form.value, !!props.share?.hasPassword) : null)

const title = computed(() => {
	if (props.share) return t('sharing.settingsTitle')
	return created.value ? t('sharing.createdTitle') : t('sharing.title')
})

watch(open, (v) => {
	if (!v) return
	expiryHours.value = '0'
	error.value = null
	created.value = null
	submitted.value = false
	form.value = protectionForm(props.share)
}, { immediate: true })

async function submit() {
	submitted.value = true
	if (formError.value) return
	creating.value = true
	error.value = null
	try {
		if (props.share) {
			const { data: saved } = await Api.updateShare({ path: { id: props.share.id }, body: protectionChanges(props.share, form.value) })
			emit('saved', saved)
			open.value = false
			return
		}
		const hours = Number(expiryHours.value)
		const expiresAt = hours ? new Date(Date.now() + hours * 3600_000).toISOString() : null
		const { data: share } = await Api.shareFile({ path: { id: props.file.id }, body: { expiresAt, ...createProtection(form.value) } })
		created.value = share
		emit('created', share)
		await copy(share.url)
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		creating.value = false
	}
}
</script>
