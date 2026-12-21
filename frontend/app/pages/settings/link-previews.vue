<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('linkPreviews.title')" :description="t('linkPreviews.intro')" docs="/library/link-previews" />

		<UAlert
			v-if="loadError"
			color="error"
			variant="subtle"
			icon="i-lucide-circle-alert"
			:title="t('linkPreviews.loadFailed')"
			:description="loadError"
			:actions="[{ label: t('common.retry'), color: 'neutral', variant: 'outline', loading: status === 'pending', onClick: () => refresh() }]"
			data-testid="link-preview-load-error"
		/>
		<div v-else-if="!loaded" class="space-y-3" data-testid="link-preview-loading">
			<USkeleton class="h-6 w-48" />
			<USkeleton class="h-9 w-full max-w-xl" />
			<USkeleton class="h-9 w-full max-w-xl" />
		</div>
		<div v-else class="grid gap-8 lg:grid-cols-[minmax(0,1fr)_minmax(0,20rem)]">
			<form class="space-y-4" data-testid="link-preview-form" @submit.prevent="save">
				<fieldset :disabled="saving" class="min-w-0 space-y-4">
					<USwitch v-model="form.enabled" :label="t('linkPreviews.enabled')" :description="t('linkPreviews.enabledHelp')" data-testid="link-preview-enabled" />

					<template v-if="form.enabled">
						<UFormField :label="t('linkPreviews.titleLabel')" name="title" :help="t('linkPreviews.titleHelp')">
							<UInput v-model="form.title" :maxlength="linkPreviewLimit('title')" placeholder="{file.name}" class="w-full" data-testid="link-preview-title" @focus="focused = 'title'" />
						</UFormField>
						<UFormField :label="t('linkPreviews.descriptionLabel')" name="description" :help="t('linkPreviews.descriptionHelp')">
							<UTextarea v-model="form.description" :maxlength="linkPreviewLimit('description')" :rows="2" autoresize class="w-full" data-testid="link-preview-description" @focus="focused = 'description'" />
						</UFormField>
						<UFormField :label="t('linkPreviews.siteNameLabel')" name="siteName" :help="t('linkPreviews.siteNameHelp')">
							<UInput v-model="form.siteName" :maxlength="linkPreviewLimit('siteName')" :placeholder="siteNamePlaceholder" class="w-full" data-testid="link-preview-site-name" @focus="focused = 'siteName'" />
						</UFormField>
						<UFormField :label="t('linkPreviews.colorLabel')" name="color" :help="t('linkPreviews.colorHelp')">
							<div class="flex gap-2">
								<UPopover>
									<UButton color="neutral" variant="outline" :aria-label="t('linkPreviews.pickColor')" data-testid="link-preview-color-picker">
										<span class="size-4 rounded-sm border border-default" :class="sample.color ? '' : 'bg-elevated'" :style="sample.color ? { backgroundColor: sample.color } : undefined" />
									</UButton>
									<template #content>
										<UColorPicker v-model="pickerColor" class="p-2" />
									</template>
								</UPopover>
								<UInput v-model="form.color" maxlength="7" placeholder="#7560C5" class="w-32 font-mono" data-testid="link-preview-color" />
								<UButton v-if="form.color" color="neutral" variant="ghost" @click="form.color = ''">
									{{ t('linkPreviews.noColor') }}
								</UButton>
							</div>
						</UFormField>

						<div class="space-y-2">
							<p class="text-meta text-muted">
								{{ t('linkPreviews.variablesHint') }}
							</p>
							<div class="flex flex-wrap gap-1.5" data-testid="link-preview-variables">
								<UTooltip v-for="v in linkPreviewVariables" :key="v" :text="t(`linkPreviews.variables.${v.replace('.', '_')}`)">
									<UButton size="xs" color="neutral" variant="outline" class="font-mono" @click="insert(v)">
										{{ variableToken(v) }}
									</UButton>
								</UTooltip>
							</div>
						</div>
					</template>
				</fieldset>

				<UAlert v-if="error" color="error" variant="subtle" icon="i-lucide-circle-alert" :title="error" />
				<UButton type="submit" :loading="saving" :disabled="!dirty || saving" data-testid="link-preview-save">
					{{ t('common.save') }}
				</UButton>
			</form>

			<div class="space-y-2">
				<p class="text-meta text-muted">
					{{ t('linkPreviews.previewLabel') }}
				</p>
				<div v-if="form.enabled" class="flex overflow-hidden rounded-md border border-default bg-elevated/50" data-testid="link-preview-sample">
					<div class="w-1 shrink-0" :class="sample.color ? '' : 'bg-accented'" :style="sample.color ? { backgroundColor: sample.color } : undefined" />
					<div class="min-w-0 flex-1 space-y-1.5 p-3">
						<p class="text-xs text-muted truncate">
							{{ sample.siteName }}
						</p>
						<p class="font-medium text-highlighted break-words">
							{{ sample.title }}
						</p>
						<p v-if="sample.description" class="text-sm text-toned whitespace-pre-line break-words">
							{{ sample.description }}
						</p>
						<div class="mt-2 flex aspect-video items-center justify-center rounded-sm bg-accented/60 text-muted">
							<UIcon name="i-lucide-image" class="size-8" />
						</div>
					</div>
				</div>
				<p v-else class="rounded-md border border-default p-3 text-sm text-muted" data-testid="link-preview-sample">
					{{ t('linkPreviews.offPreview', { name: sampleValues['file.name'] }) }}
				</p>
				<p class="text-meta text-muted">
					{{ t('linkPreviews.previewNote') }}
				</p>
			</div>
		</div>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const toast = useToast()
const me = useState<Me | null>('me')

const { data: loaded, error: loadFailure, status, refresh } = await useAsyncData('link-previews', () => Api.getLinkPreviewSettings().then(r => r.data))
// Until the saved settings load, the form isn't shown, so defaults can't be saved over them.
const loadError = computed(() => loadFailure.value && !loaded.value ? problemMessage(loadFailure.value) : null)
const saved = ref(linkPreviewForm(loaded.value))
const form = ref(linkPreviewForm(loaded.value))
watch(loaded, (value) => {
	saved.value = linkPreviewForm(value)
	form.value = linkPreviewForm(value)
})
const dirty = computed(() => JSON.stringify(linkPreviewSaveBody(form.value, saved.value)) !== JSON.stringify(linkPreviewBody(saved.value)))

const sampleValues = computed<Record<LinkPreviewVariable, string>>(() => ({
	'file.name': t('linkPreviews.sampleName'),
	'file.size': formatBytes(1_258_291),
	'file.type': 'image/png',
	'file.uploaded': new Date().toLocaleDateString('en-US', { dateStyle: 'medium', timeZone: accountTimeZone() }),
	'file.width': '1920',
	'file.height': '1080',
	'user.name': me.value?.name ?? '',
}))
const sample = computed(() => linkPreviewSample(form.value, sampleValues.value))

const pickerColor = computed({
	get: () => sample.value.color ?? '#7560C5',
	set: (value: string | undefined) => { form.value.color = value?.toUpperCase() ?? '' },
})

type TemplateField = 'title' | 'description' | 'siteName'
const focused = ref<TemplateField>('title')
const siteNamePlaceholder = defaultLinkPreviewSiteName

const variableToken = (v: LinkPreviewVariable) => `{${v}}`

const limits = () => ({ title: linkPreviewLimit('title'), description: linkPreviewLimit('description'), siteName: linkPreviewLimit('siteName') })

function insert(variable: LinkPreviewVariable) {
	const next = insertLinkPreviewVariable(form.value[focused.value], variable, focused.value)
	if (next === null) {
		error.value = t(`linkPreviews.errors.${focused.value}TooLong`, limits())
		return
	}
	error.value = null
	form.value[focused.value] = next
}

const saving = ref(false)
const error = ref<string | null>(null)

async function save() {
	const invalid = linkPreviewError(form.value)
	if (invalid) {
		error.value = t(`linkPreviews.errors.${invalid}`, limits())
		return
	}
	error.value = null
	saving.value = true
	try {
		const { data } = await Api.updateLinkPreviewSettings({ body: linkPreviewSaveBody(form.value, saved.value) })
		saved.value = linkPreviewForm(data)
		form.value = linkPreviewForm(data)
		toast.add({ title: t('linkPreviews.saved'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		saving.value = false
	}
}
</script>
