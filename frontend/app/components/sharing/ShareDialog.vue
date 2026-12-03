<template>
	<UModal v-model:open="open" :title="created ? t('sharing.createdTitle') : t('sharing.title')" :description="file.name" :ui="{ description: 'truncate' }">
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
				</p>
			</div>
			<form v-else id="create-share" class="space-y-5" @submit.prevent="create">
				<div class="flex gap-3 rounded-lg border border-default bg-muted p-3">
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
				<UFormField :label="t('fileDetail.expiryLabel')" name="expiry">
					<URadioGroup v-model="expiryHours" :items="expiryItems" />
				</UFormField>
				<UAlert v-if="error" color="error" variant="subtle" :title="t('fileDetail.createLinkError')" :description="error" icon="i-lucide-circle-alert" />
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
					<UButton type="submit" form="create-share" icon="i-lucide-link" :loading="creating">
						{{ t('sharing.create') }}
					</UButton>
				</template>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ file: { id: string, name: string } }>()
const emit = defineEmits<{ created: [share: Share] }>()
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

watch(open, (v) => {
	if (!v) return
	expiryHours.value = '0'
	error.value = null
	created.value = null
})

async function create() {
	creating.value = true
	error.value = null
	try {
		const hours = Number(expiryHours.value)
		const expiresAt = hours ? new Date(Date.now() + hours * 3600_000).toISOString() : null
		const { data: share } = await Api.shareFile({ path: { id: props.file.id }, body: { expiresAt } })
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
