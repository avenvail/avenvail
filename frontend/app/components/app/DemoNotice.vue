<template>
	<div v-if="!collapsed" class="rounded-md border border-default bg-default p-2.5 text-xs/5 text-muted" data-testid="demo-notice">
		<p class="flex items-center gap-1.5 font-medium text-highlighted">
			<UIcon name="i-lucide-flask-conical" class="size-3.5 shrink-0" />
			{{ t('demo.title') }}
		</p>
		<p class="mt-0.5">
			{{ t('demo.notice') }}
		</p>
		<UAlert v-if="storageFull" color="warning" variant="subtle" icon="i-lucide-hard-drive" class="mt-2" :title="t('demo.storageFull.title')" :description="t('demo.storageFull.body')" :ui="{ title: 'text-xs', description: 'text-xs' }" data-testid="demo-storage-full" />
		<UButton :label="t('demo.reset')" icon="i-lucide-rotate-ccw" color="neutral" variant="link" size="xs" class="-ms-1.5 mt-0.5" @click="confirming = true" />
	</div>
	<UTooltip v-else :text="t('demo.notice')">
		<UButton icon="i-lucide-flask-conical" color="neutral" variant="ghost" square block :aria-label="t('demo.reset')" @click="confirming = true" />
	</UTooltip>
	<AppConfirmDialog v-model:open="confirming" :title="t('demo.resetTitle')" :description="t('demo.resetBody')" :confirm-label="t('demo.reset')" :busy="busy" @confirm="reset" />
</template>

<script setup lang="ts">
defineProps<{ collapsed?: boolean }>()

const { t } = useI18n()
const confirming = ref(false)
const busy = ref(false)
const storageFull = ref(false)

function onStorage(event: Event) {
	storageFull.value = !!(event as CustomEvent<{ full: boolean }>).detail?.full
}
onMounted(() => window.addEventListener(demoStorageEvent, onStorage))
onBeforeUnmount(() => window.removeEventListener(demoStorageEvent, onStorage))

async function reset() {
	busy.value = true
	// Answered by the demo's service worker, which puts the sample library back.
	await fetch('/__demo/reset', { method: 'POST' })
	window.location.assign('/')
}
</script>
