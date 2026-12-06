<template>
	<UModal v-model:open="open" :title="created ? t('shortLinks.createdTitle') : t('shortLinks.newTitle')" :description="created ? created.target : t('shortLinks.newDescription')" :ui="{ content: 'sm:max-w-140', description: 'truncate' }">
		<template #body>
			<div v-if="created" class="space-y-4" data-testid="short-link-created">
				<div class="flex items-start gap-3">
					<UIcon name="i-lucide-circle-check" class="size-5 shrink-0 text-success mt-0.5" />
					<p class="text-muted">
						{{ t('shortLinks.createdHelp') }}
					</p>
				</div>
				<UInput :model-value="created.url" readonly :aria-label="t('shortLinks.linkLabel')" class="w-full" :ui="{ base: 'font-mono text-code' }" @focus="($event.target as HTMLInputElement).select()" />
				<div class="flex flex-wrap gap-2">
					<UButton icon="i-lucide-copy" @click="copy(created.url)">
						{{ t('fileDetail.copyLink') }}
					</UButton>
					<UButton icon="i-lucide-external-link" color="neutral" variant="outline" :to="created.url" target="_blank">
						{{ t('shortLinks.open') }}
					</UButton>
				</div>
			</div>
			<form v-else id="short-link-form" class="space-y-5" novalidate data-testid="short-link-form" @submit.prevent="submit">
				<UFormField :label="t('shortLinks.urlLabel')" name="url" required :error="formError === 'urlInvalid' ? t('shortLinks.urlInvalid') : undefined">
					<UInput v-model="form.url" inputmode="url" class="w-full" :maxlength="4096" placeholder="https://example.com/a/long/page" autofocus data-testid="short-link-url" />
				</UFormField>
				<UFormField :label="t('shortLinks.codeLabel')" :hint="t('shortLinks.optional')" :description="t('shortLinks.codeHelp')" name="code" :error="formError === 'codeInvalid' ? t('shortLinks.codeInvalid') : undefined">
					<div class="flex items-center gap-2">
						<span class="shrink-0 font-mono text-code text-muted" aria-hidden="true">{{ prefix }}</span>
						<UInput v-model="form.code" class="min-w-0 flex-1" :maxlength="64" :placeholder="t('shortLinks.codePlaceholder')" :ui="{ base: 'font-mono text-code' }" data-testid="short-link-code" />
					</div>
				</UFormField>
				<AppExpiryField
					v-model:hours="form.expiryHours" v-model:at="form.expiresAt" :label="t('shortLinks.expiryLabel')" :presets="[0, 24, 24 * 7, 24 * 30]"
					:error="formError === 'expiryInvalid' ? t('expiry.invalid') : undefined"
				/>
				<UAlert v-if="error" color="error" variant="subtle" :title="t('shortLinks.createError')" :description="error" icon="i-lucide-circle-alert" />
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
					<UButton type="submit" form="short-link-form" :loading="creating" data-testid="short-link-create">
						{{ t('shortLinks.create') }}
					</UButton>
				</template>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ initialUrl?: string }>()
const emit = defineEmits<{ created: [link: ShortLink] }>()
const open = defineModel<boolean>('open', { default: false })

const { t } = useI18n()
const copy = useCopyLink()

const prefix = computed(() => `${window.location.host}/l/`)
const form = ref(shortLinkForm())
const submitted = ref(false)
const formError = computed(() => submitted.value ? shortLinkFormError(form.value) : null)
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<ShortLink | null>(null)

watch(open, (v) => {
	if (!v) return
	form.value = shortLinkForm(props.initialUrl)
	submitted.value = false
	error.value = null
	created.value = null
}, { immediate: true })

async function submit() {
	submitted.value = true
	if (formError.value) return
	creating.value = true
	error.value = null
	try {
		const { data: link } = await Api.createShortLink({ body: shortLinkBody(form.value) })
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
