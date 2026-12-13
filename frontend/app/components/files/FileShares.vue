<template>
	<section class="flex flex-col gap-2" data-testid="file-shares">
		<div class="flex items-center justify-between gap-2">
			<h3 class="font-semibold text-highlighted">
				{{ t('fileDetail.shareLinks') }}<span v-if="liveCount" class="ms-1 font-normal text-muted tabular-nums">({{ liveCount }})</span>
			</h3>
			<UButton v-if="liveCount" icon="i-lucide-plus" color="neutral" variant="ghost" size="xs" @click="shareOpen = true">
				{{ t('fileDetail.newLink') }}
			</UButton>
		</div>
		<SharingShareDialog v-model:open="shareOpen" :target="target" @created="emit('created', $event)" />
		<SharingShareDialog v-model:open="editOpen" :target="target" :share="editing" @saved="saved" />
		<div v-if="!liveCount" class="flex items-center gap-3 p-3 rounded-lg border border-dashed border-default" data-testid="share-empty">
			<UIcon name="i-lucide-link-2-off" class="size-5 shrink-0 text-dimmed" />
			<p class="min-w-0 flex-1 text-sm text-muted">
				{{ t('fileDetail.noLinks') }}
			</p>
			<UButton icon="i-lucide-plus" color="neutral" variant="outline" size="xs" class="shrink-0" @click="shareOpen = true">
				{{ t('fileDetail.createLink') }}
			</UButton>
		</div>
		<ul v-if="visibleShares.length" id="file-share-list" class="flex flex-col gap-2" data-testid="share-list">
			<FilesShareLinkCard
				v-for="s in visibleShares" :key="s.id" :share="s"
				@copy="copy(s.url)" @edit="editing = s" @revoke="revoking = s"
			/>
		</ul>
		<div v-if="liveCount > collapsedLimit || revokedCount" class="flex flex-wrap items-center gap-x-4 gap-y-1">
			<UButton
				v-if="liveCount > collapsedLimit" color="neutral" variant="link" size="xs" class="px-0"
				:trailing-icon="expanded ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
				:aria-expanded="expanded" aria-controls="file-share-list" @click="expanded = !expanded"
			>
				{{ expanded ? t('fileDetail.showFewerLinks') : t('fileDetail.showAllLinks', { n: liveCount }) }}
			</UButton>
			<UButton
				v-if="revokedCount" color="neutral" variant="link" size="xs" class="px-0"
				:trailing-icon="showRevoked ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
				:aria-expanded="showRevoked" aria-controls="file-share-list" @click="showRevoked = !showRevoked"
			>
				{{ showRevoked ? t('fileDetail.hideRevoked') : t('fileDetail.showRevoked', { n: revokedCount }) }}
			</UButton>
			<UButton
				v-if="liveCount > collapsedLimit" :to="{ path: '/shares', query: { file: file.id, state: 'all' } }" color="neutral" variant="link" size="xs"
				trailing-icon="i-lucide-arrow-right" class="px-0 ms-auto"
			>
				{{ t('fileDetail.manageLinks') }}
			</UButton>
		</div>

		<AppConfirmDialog v-model:open="revokeOpen" :title="t('fileDetail.revokeTitle')" :confirm-label="t('common.revoke')" @confirm="revoke">
			<p class="text-sm">
				{{ t('fileDetail.revokeBody') }}
			</p>
		</AppConfirmDialog>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ file: FileDetail }>()
const target = computed<ShareTarget>(() => ({ kind: 'file', id: props.file.id, name: props.file.name, mimeType: props.file.mimeType }))
const emit = defineEmits<{ created: [share: Share], changed: [] }>()

const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const copy = useCopyLink()

const collapsedLimit = 3
const showRevoked = ref(false)
const expanded = ref(false)
const shares = computed(() => [...(props.file.shares ?? [])].reverse())
const liveShares = computed(() => shares.value.filter(s => !s.revokedAt))
const revokedShares = computed(() => shares.value.filter(s => s.revokedAt))
const revokedCount = computed(() => revokedShares.value.length)
const visibleShares = computed(() => [
	...(expanded.value ? liveShares.value : liveShares.value.slice(0, collapsedLimit)),
	...(showRevoked.value ? revokedShares.value : []),
])
watch(() => props.file.id, () => {
	showRevoked.value = false
	expanded.value = false
})

const liveCount = computed(() => liveShares.value.length)
const shareOpen = ref(false)

const editing = ref<Share | null>(null)
const editOpen = computed({
	get: () => !!editing.value,
	set: (v) => { if (!v) editing.value = null },
})

function saved(updated: Share) {
	const share = props.file.shares?.find(s => s.id === updated.id)
	if (share) Object.assign(share, updated)
	emit('changed')
}

const revoking = ref<Share | null>(null)
const revokeOpen = computed({
	get: () => !!revoking.value,
	set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
	const share = revoking.value
	if (!share) return
	try {
		await Api.revokeShare({ path: { id: share.id } })
		share.active = false
		share.revokedAt = new Date().toISOString()
		emit('changed')
		toast.add({ title: t('fileDetail.linkRevoked'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('fileDetail.revokeLinkError'), e)
	}
	finally {
		revoking.value = null
	}
}
</script>
