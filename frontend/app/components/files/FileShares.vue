<template>
	<section class="flex flex-col gap-2">
		<div class="flex items-center justify-between gap-2">
			<h3 class="font-semibold text-highlighted">
				{{ t('fileDetail.shareLinks') }}
			</h3>
			<UButton icon="i-lucide-plus" color="neutral" variant="outline" size="xs" @click="shareOpen = true">
				{{ t('fileDetail.newLink') }}
			</UButton>
		</div>
		<SharingShareDialog v-model:open="shareOpen" :file="file" @created="emit('created', $event)" />
		<SharingShareDialog v-model:open="editOpen" :file="file" :share="editing" @saved="saved" />
		<p v-if="visibleShares.length === 0" class="text-sm text-muted">
			{{ t('fileDetail.noLinks') }}
		</p>
		<ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="share-list">
			<li v-for="s in visibleShares" :key="s.id" class="p-2 flex items-center gap-2">
				<div class="min-w-0 flex-1">
					<div class="flex items-center gap-1.5 min-w-0">
						<UIcon v-if="s.hasPassword" name="i-lucide-lock" class="size-3.5 shrink-0 text-muted" :aria-label="t('sharing.passwordProtected')" />
						<code class="block text-code truncate" :class="{ 'text-muted line-through': !s.active }">{{ s.url }}</code>
					</div>
					<p class="text-meta text-muted mt-0.5 tabular-nums">
						<span v-if="s.revokedAt">
							{{ t('fileDetail.revokedOn', { date: formatDate(s.revokedAt) }) }}
						</span>
						<span v-else-if="s.expiresAt">
							{{ t(s.active ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatDate(s.expiresAt) }) }}
						</span>
						<span v-else>
							{{ t('fileDetail.expiry.never') }}
						</span>
						<span> · {{ shareActivity(s) }}</span>
					</p>
				</div>
				<UButton v-if="!s.revokedAt" icon="i-lucide-settings-2" size="xs" color="neutral" variant="ghost" :aria-label="t('sharing.settingsTitle')" @click="editing = s" />
				<UButton v-if="s.active" icon="i-lucide-copy" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.copyLink')" @click="copy(s.url)" />
				<UButton v-if="!s.revokedAt" icon="i-lucide-ban" size="xs" color="error" variant="ghost" :aria-label="t('fileDetail.revokeLink')" @click="revoking = s" />
			</li>
		</ul>
		<UButton
			v-if="revokedCount" color="neutral" variant="link" size="xs" class="self-start px-0"
			:trailing-icon="showRevoked ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
			:aria-expanded="showRevoked" @click="showRevoked = !showRevoked"
		>
			{{ showRevoked ? t('fileDetail.hideRevoked') : t('fileDetail.showRevoked', { n: revokedCount }) }}
		</UButton>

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
const emit = defineEmits<{ created: [share: Share], changed: [] }>()

const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const copy = useCopyLink()

const shares = computed(() => [...(props.file.shares ?? [])].reverse())
const showRevoked = ref(false)
const revokedCount = computed(() => shares.value.filter(s => s.revokedAt).length)
const visibleShares = computed(() => showRevoked.value ? shares.value : shares.value.filter(s => !s.revokedAt))
watch(() => props.file.id, () => { showRevoked.value = false })

const shareOpen = ref(false)
const shareActivity = useShareActivity()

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
