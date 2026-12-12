<template>
	<UModal v-model:open="open" :title="title" :description="description" :ui="{ content: 'sm:max-w-140', description: 'truncate' }">
		<template #body>
			<div v-if="created" class="space-y-4" data-testid="share-created">
				<div class="flex items-start gap-3">
					<UIcon name="i-lucide-circle-check" class="size-5 shrink-0 text-success mt-0.5" />
					<p class="text-muted">
						{{ created.expiresAt ? t('fileDetail.expiresOn', { date: formatDate(created.expiresAt) }) : t('sharing.noExpiry') }}
						<template v-if="created.hasPassword">
							· {{ t('sharing.passwordProtected') }}
						</template>
						<template v-if="created.maxDownloads != null">
							· {{ t('sharing.downloadLimit', { n: created.maxDownloads }, created.maxDownloads) }}
						</template>
					</p>
				</div>
				<UInput :model-value="created.url" readonly :aria-label="t('sharing.linkLabel')" class="w-full" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
				<div class="flex flex-wrap gap-2">
					<UButton icon="i-lucide-copy" @click="copy(created.url)">
						{{ t('fileDetail.copyLink') }}
					</UButton>
					<UButton icon="i-lucide-external-link" color="neutral" variant="outline" :to="created.url" target="_blank">
						{{ t('sharing.openLink') }}
					</UButton>
				</div>
			</div>
			<form v-else id="share-form" class="space-y-5" @submit.prevent="submit">
				<div v-if="!share" class="flex gap-3 rounded-lg border border-default bg-muted p-3">
					<UIcon :name="accessStatus.shared.icon" class="size-5 shrink-0 text-muted mt-0.5" />
					<div class="space-y-1">
						<p class="font-medium text-highlighted">
							{{ t('sharing.anyoneTitle') }}
						</p>
						<p class="text-muted">
							{{ t(`sharing.anyoneBody.${target.kind}`) }}
						</p>
					</div>
				</div>
				<UFormField name="name" :label="t('sharing.nameLabel')" :hint="t('sharing.optional')" :help="t(target.kind === 'file' ? 'sharing.nameHelp' : 'sharing.nameHelpMany')">
					<UInput v-model="name" :maxlength="100" :placeholder="t('sharing.namePlaceholder')" class="w-full" data-testid="share-name" />
				</UFormField>
				<AppExpiryField
					v-if="!share" v-model:hours="expiryHours" v-model:at="expiresAt" :label="t('fileDetail.expiryLabel')" :presets="[0, 1, 24, 24 * 7, 24 * 30]"
					:error="submitted && expiryInvalid(expiryHours, expiresAt) ? t('expiry.invalid') : undefined"
				/>
				<UCollapsible v-model:open="protectionOpen" :class="share ? undefined : 'border-t border-default pt-2'">
					<UButton
						v-if="!share" color="neutral" variant="ghost" class="group px-0 w-full justify-between" trailing-icon="i-lucide-chevron-down"
						:ui="{ trailingIcon: 'transition-transform group-data-[state=open]:rotate-180' }" data-testid="share-protection"
					>
						<span class="flex min-w-0 items-baseline gap-2">
							<span>{{ t('sharing.protection') }}</span>
							<span class="truncate text-meta font-normal text-muted">{{ protectionSummary }}</span>
						</span>
					</UButton>
					<template #content>
						<div class="space-y-5" :class="{ 'pt-3': !share }">
							<UFormField name="password" :error="formError === 'passwordRequired' ? t('sharing.passwordRequired') : undefined">
								<UCheckbox v-model="form.requirePassword" :label="t('sharing.requirePassword')" :description="t(target.kind === 'file' ? 'sharing.requirePasswordHelp' : 'sharing.requirePasswordHelpMany')" />
								<UInput
									v-if="form.requirePassword" v-model="form.password" type="password" autocomplete="new-password" class="mt-2 w-full"
									:maxlength="200" :aria-label="t('sharing.passwordLabel')" :placeholder="share?.hasPassword ? t('sharing.keepPassword') : t('sharing.passwordLabel')"
								/>
							</UFormField>
							<UFormField name="maxDownloads" :error="formError === 'limitInvalid' ? t('sharing.limitInvalid') : undefined">
								<UCheckbox v-model="form.limitDownloads" :label="t('sharing.limitDownloads')" :description="t(target.kind === 'file' ? 'sharing.limitDownloadsHelp' : 'sharing.limitDownloadsHelpMany')" />
								<UInputNumber
									v-if="form.limitDownloads" v-model="form.maxDownloads" :min="1" :max="1000000" class="mt-2 w-40"
									:aria-label="t('sharing.maxDownloadsLabel')"
								/>
							</UFormField>
						</div>
					</template>
				</UCollapsible>
				<UCheckbox
					v-if="offersCaptions"
					v-model="includeCaptions"
					:label="t('sharing.includeCaptions')"
					:description="t('sharing.includeCaptionsHelp')"
					data-testid="share-include-captions"
				/>
				<UAlert v-if="error" color="error" variant="subtle" :title="share ? t('sharing.saveError') : t('fileDetail.createLinkError')" :description="error" icon="i-lucide-circle-alert" />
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
					<UButton type="submit" form="share-form" :loading="creating">
						{{ share ? t('common.save') : t('sharing.create') }}
					</UButton>
				</template>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ target: ShareTarget, share?: Share | null }>()
const emit = defineEmits<{ created: [share: Share], saved: [share: Share] }>()
const open = defineModel<boolean>('open', { default: false })

const { t } = useI18n()
const copy = useCopyLink()

const expiryHours = ref(0)
const expiresAt = ref('')
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<Share | null>(null)
const form = ref(protectionForm())
const name = ref('')
const includeCaptions = ref(false)
const offersCaptions = computed(() => props.target.kind === 'file' && !!props.target.mimeType && isTranscribable(props.target.mimeType))
const submitted = ref(false)
const protectionOpen = ref(false)
const protectionSummary = computed(() => {
	const parts = [
		form.value.requirePassword ? t('sharing.passwordProtected') : null,
		form.value.limitDownloads && form.value.maxDownloads ? t('sharing.downloadLimit', { n: form.value.maxDownloads }, form.value.maxDownloads) : null,
	].filter(Boolean)
	return parts.length ? parts.join(' · ') : t('uploadRequests.noRestrictions')
})
const formError = computed(() => submitted.value ? protectionFormError(form.value, !!props.share?.hasPassword) : null)

watch(formError, (e) => {
	if (e) protectionOpen.value = true
})

const description = computed(() => shareTargetLabel(props.target, t))

const title = computed(() => {
	if (props.share) return t('sharing.settingsTitle')
	return created.value ? t('sharing.createdTitle') : t('sharing.title')
})

watch(open, (v) => {
	if (!v) return
	expiryHours.value = 0
	expiresAt.value = ''
	error.value = null
	created.value = null
	submitted.value = false
	form.value = protectionForm(props.share)
	name.value = props.share?.name ?? ''
	includeCaptions.value = props.share?.includeCaptions ?? false
	protectionOpen.value = !!props.share
}, { immediate: true })

async function submit() {
	submitted.value = true
	if (formError.value || (!props.share && expiryInvalid(expiryHours.value, expiresAt.value))) return
	creating.value = true
	error.value = null
	try {
		if (props.share) {
			const { data: saved } = await Api.updateShare({ path: { id: props.share.id }, body: {
				...protectionChanges(props.share, form.value),
				...nameChange(props.share, name.value),
				...(offersCaptions.value && includeCaptions.value !== props.share.includeCaptions ? { includeCaptions: includeCaptions.value } : {}),
			} })
			emit('saved', saved)
			open.value = false
			return
		}
		const body = { expiresAt: expiryInstant(expiryHours.value, expiresAt.value), ...createProtection(form.value), name: linkName(name.value) }
		const target = props.target
		const { data: share } = target.kind === 'file'
			? await Api.shareFile({ path: { id: target.id }, body: { ...body, includeCaptions: offersCaptions.value && includeCaptions.value } })
			: await Api.createShare({ body: { ...body, ...(target.kind === 'files' ? { fileIds: target.ids } : { folderId: target.id }) } })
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
