<template>
	<div class="space-y-4">
		<dl v-if="info && info.storage" class="grid grid-cols-[max-content_1fr] gap-x-6 gap-y-1 tabular-nums">
			<dt class="text-muted">
				{{ t('storage.provider') }}
			</dt>
			<dd>{{ providerLabel }}</dd>
			<template v-if="info.storage.endpoint">
				<dt class="text-muted">
					{{ t('storage.endpoint') }}
				</dt>
				<dd class="break-all">
					{{ info.storage.endpoint }}
				</dd>
			</template>
			<template v-if="info.storage.bucket">
				<dt class="text-muted">
					{{ t('storage.bucket') }}
				</dt>
				<dd>{{ info.storage.bucket }}<span v-if="info.storage.prefix" class="text-muted">/{{ info.storage.prefix }}</span></dd>
			</template>
			<template v-if="info.storage.availableBytes !== null">
				<dt class="text-muted">
					{{ t('storage.freeSpace') }}
				</dt>
				<dd>{{ formatBytes(info.storage.availableBytes) }}</dd>
			</template>
			<dt class="text-muted">
				{{ t('storage.uploadLimit') }}
			</dt>
			<dd>{{ t('storage.perFile', { size: formatBytes(info.maxUploadBytes) }) }}</dd>
		</dl>

		<div class="flex items-center gap-3">
			<UButton icon="i-lucide-hard-drive-upload" color="neutral" variant="outline" :loading="testing" @click="test">
				{{ t('storage.test') }}
			</UButton>
			<span v-if="result" class="text-sm flex items-center gap-1" :class="result.ok ? 'text-success' : 'text-error'">
				<UIcon :name="result.ok ? 'i-lucide-circle-check' : 'i-lucide-circle-x'" class="size-4" />
				{{ result.ok ? t('storage.works') : t('storage.failed') }}
			</span>
		</div>

		<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
		<ul v-if="result" class="text-sm space-y-1">
			<li v-for="s in result.steps" :key="s.name" class="flex items-start gap-2">
				<UIcon :name="s.ok ? 'i-lucide-check' : 'i-lucide-x'" class="size-4 mt-0.5 shrink-0" :class="s.ok ? 'text-success' : 'text-error'" />
				<span class="w-24 shrink-0">{{ stepLabel(s.name) }}</span>
				<span v-if="s.ok" class="text-muted tabular-nums">{{ t('storage.elapsed', { ms: s.elapsedMs }) }}</span>
				<span v-else class="text-error break-words min-w-0">{{ s.error }}</span>
			</li>
		</ul>
		<div class="text-meta text-muted space-y-1" data-testid="storage-config-hint">
			<p>
				{{ t('storage.configHint') }}
				<AppDocsLink path="/self-hosting/configuration#storage" :label="t('storage.configDocs')" class="align-baseline" />
			</p>
			<p>
				{{ t('storage.switchHint') }}
				<AppDocsLink path="/self-hosting/backups#moving-between-local-and-s3-storage" :label="t('storage.switchDocs')" class="align-baseline" />
			</p>
		</div>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ info: InstanceInfo | null, autoTest?: boolean }>()

const { t, te } = useI18n()
const testing = ref(false)
const result = ref<StorageTestResult | null>(null)
const error = ref<string | null>(null)

const providerLabel = computed(() => t(props.info?.storage?.provider === 's3' ? 'storage.providerS3' : 'storage.providerLocal'))
const stepLabel = (name: string) => te(`storage.step.${name}`) ? t(`storage.step.${name}`) : name

async function test() {
	testing.value = true
	error.value = null
	result.value = null
	try {
		result.value = (await Api.testStorage()).data
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		testing.value = false
	}
}

onMounted(() => {
	if (props.autoTest) test()
})
</script>
