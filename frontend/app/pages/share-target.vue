<template>
	<UDashboardPanel id="share-target">
		<template #header>
			<UDashboardNavbar :title="t('shareTarget.title')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<div class="max-w-2xl space-y-4">
				<p v-if="loading" class="text-muted">
					{{ t('shareTarget.loading') }}
				</p>

				<template v-else-if="!items.length">
					<UAlert
						:color="failed ? 'error' : 'neutral'" variant="subtle"
						:icon="failed ? 'i-lucide-circle-alert' : 'i-lucide-share-2'"
						:title="t(failed ? 'shareTarget.failedTitle' : 'shareTarget.emptyTitle')"
						:description="t(failed ? 'shareTarget.failedBody' : 'shareTarget.emptyBody')"
						data-testid="share-empty"
					/>
					<UButton to="/" color="neutral" variant="outline" icon="i-lucide-folder">
						{{ t('shareTarget.openFiles') }}
					</UButton>
				</template>

				<template v-else>
					<p class="text-toned">
						{{ t('shareTarget.intro', { n: items.length }, items.length) }}
					</p>
					<ul class="divide-y divide-default rounded-lg border border-default" data-testid="share-items">
						<li v-for="(file, i) in items" :key="i" class="flex items-center gap-3 ps-4 pe-2 py-2">
							<UIcon :name="file.type.startsWith('image/') ? 'i-lucide-image' : file === textFile ? 'i-lucide-file-text' : 'i-lucide-file'" class="size-4 shrink-0 text-muted" />
							<div class="min-w-0 flex-1">
								<p class="truncate text-default" :title="file.name">
									{{ file.name }}
								</p>
								<p class="text-meta text-muted tabular-nums">
									{{ file === textFile ? t('shareTarget.textFile') : formatBytes(file.size) }}
								</p>
							</div>
							<UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" :aria-label="t('shareTarget.remove', { name: file.name })" @click="remove(file)" />
						</li>
					</ul>
					<div class="flex flex-wrap gap-2">
						<UButton icon="i-lucide-upload" data-testid="share-upload" @click="upload">
							{{ t('shareTarget.upload', { n: items.length }, items.length) }}
						</UButton>
						<UButton color="neutral" variant="ghost" @click="discard">
							{{ t('common.cancel') }}
						</UButton>
					</div>
				</template>
			</div>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
const { t } = useI18n()
const route = useRoute()

const loading = ref(true)
const failed = ref(route.query.error !== undefined)
const items = shallowRef<File[]>([])
const textFile = shallowRef<File | null>(null)

const id = route.query.id

onMounted(async () => {
	try {
		if (!('caches' in window)) return
		await clearAllSharedItems(caches, { expiredOnly: true })
		const shared = await readSharedItems(id)
		if (shared) {
			textFile.value = sharedTextFile(shared, t('shareTarget.textName'))
			items.value = [...shared.files, ...(textFile.value ? [textFile.value] : [])]
		}
	}
	catch {
		failed.value = true
	}
	finally {
		loading.value = false
	}
})

async function remove(file: File) {
	items.value = items.value.filter(f => f !== file)
	if (!items.value.length) await clearSharedItems(id).catch(() => {})
}

async function upload() {
	handOverSharedUploads(items.value)
	await clearSharedItems(id).catch(() => {})
	await navigateTo('/')
}

async function discard() {
	await clearSharedItems(id).catch(() => {})
	await navigateTo('/')
}
</script>
