<template>
	<section class="space-y-8">
		<div class="space-y-4">
			<UButton icon="i-lucide-arrow-left" color="neutral" variant="link" class="px-0" to="/settings/imports">
				{{ t('imports.back') }}
			</UButton>
			<AppSectionHeader :title="t('imports.newImport')" :description="t('imports.intro')" />
			<ImportsImportSteps :step="step" />
		</div>

		<UAlert v-if="loadError" color="error" variant="subtle" :title="t('imports.loadError')" :description="problemMessage(loadError)" />

		<template v-else-if="step === 'source'">
			<URadioGroup v-model="kind" :items="sourceItems" variant="card" data-testid="import-source" />
			<UAlert v-if="capabilities && capabilities.roots.length === 0 && kind === 'folder'" color="neutral" variant="subtle" icon="i-lucide-info" :description="t('imports.noRoots')" :actions="[{ label: t('docs.addFolder'), trailingIcon: 'i-lucide-arrow-up-right', color: 'neutral', variant: 'outline', to: docs('/self-hosting/importing#make-a-folder-available'), target: '_blank' }]" data-testid="import-no-roots" />
			<div class="flex justify-end">
				<UButton trailing-icon="i-lucide-arrow-right" :disabled="!kind" @click="step = 'configure'">
					{{ t('imports.next') }}
				</UButton>
			</div>
		</template>

		<form v-else class="space-y-6" @submit.prevent="scan">
			<ImportsZiplineForm v-if="kind === 'zipline'" v-model="zipline" :roots="capabilities?.roots ?? []" @user="sourceUser" />
			<ImportsXBackBoneForm v-else-if="kind === 'xbackbone'" v-model="xbackbone" :roots="capabilities?.roots ?? []" @user="sourceUser" />
			<template v-else>
				<UFormField :label="t('imports.rootLabel')" name="root">
					<USelect v-model="root" :items="rootItems" class="w-full" />
				</UFormField>
				<UFormField :label="t('imports.pathLabel')" :help="t('imports.pathHelp')" name="path">
					<UInput v-model="path" :placeholder="t('imports.pathPlaceholder')" class="w-full font-mono" autocomplete="off" spellcheck="false" data-testid="import-path" />
				</UFormField>
			</template>
			<UFormField :label="t('imports.targetUserLabel')" :help="t('imports.targetUserHelp')" name="targetUser">
				<USelect v-model="targetUserId" :items="userItems" class="w-full" />
			</UFormField>
			<UFormField :label="t('imports.destinationLabel')" name="destination">
				<URadioGroup v-model="destination" :items="destinationItems" />
			</UFormField>
			<UFormField v-if="destination === 'folder'" :label="t('imports.folderNameLabel')" :help="t('imports.folderNameHelp')" name="folderName" required>
				<UInput v-model="folderName" class="w-full" autocomplete="off" data-testid="import-folder" @input="folderTouched = true" />
			</UFormField>

			<UAlert color="neutral" variant="subtle" icon="i-lucide-workflow" :description="t('imports.workflowsNote')" />
			<UAlert v-if="error" color="error" variant="subtle" icon="i-lucide-circle-alert" :description="error" data-testid="import-error" />

			<div class="flex justify-between gap-2">
				<UButton icon="i-lucide-arrow-left" color="neutral" variant="outline" @click="step = 'source'">
					{{ t('imports.previous') }}
				</UButton>
				<UButton type="submit" icon="i-lucide-scan-search" :loading="busy" :disabled="!sourceReady || !targetUserId || (destination === 'folder' && !folderName.trim())" data-testid="import-scan">
					{{ t('imports.scan') }}
				</UButton>
			</div>
		</form>
	</section>
</template>

<script setup lang="ts">
import type { XBackBoneRequest } from '~/components/imports/XBackBoneForm.vue'
import type { ZiplineRequest } from '~/components/imports/ZiplineForm.vue'
import * as Api from '~/api/generated'

definePageMeta({ admin: true })

const { t } = useI18n()
const docs = useDocs()
const me = useState<Me | null>('me')

const capabilities = ref<ImportCapabilities | null>(null)
const users = ref<UserAccount[]>([])
const loadError = ref<unknown>(null)

try {
	const [c, u] = await Promise.all([
		Api.getImportCapabilities().then(r => r.data),
		Api.listUsers().then(r => r.data),
	])
	capabilities.value = c
	users.value = u.items.filter(x => x.status === 'active')
}
catch (e) {
	loadError.value = e
}

const route = useRoute()
const requested = capabilities.value?.sources.find(s => s.available && s.kind === route.query.source)?.kind
const step = ref<'source' | 'configure'>(requested ? 'configure' : 'source')
const kind = ref<string | undefined>(requested ?? capabilities.value?.sources.find(s => s.available)?.kind)
const zipline = ref<ZiplineRequest | null>(null)
const xbackbone = ref<XBackBoneRequest | null>(null)

const sourceItems = computed(() => (capabilities.value?.sources ?? []).map(s => ({
	value: s.kind,
	label: t(`imports.kinds.${s.kind}.name`),
	description: s.available ? t(`imports.kinds.${s.kind}.description`) : t('imports.unavailable'),
	disabled: !s.available,
})))

const root = ref(capabilities.value?.roots[0] ?? '')
const path = ref('')
const targetUserId = ref(me.value?.id ?? '')
const destination = ref<'root' | 'folder'>('folder')
const folderName = ref('')
const folderTouched = ref(false)

watch(path, (p) => {
	if (folderTouched.value || kind.value !== 'folder') return
	const last = p.split('/').filter(Boolean).pop()
	folderName.value = last ?? t('imports.defaultFolder')
}, { immediate: true })

watch(kind, (k) => {
	if (!folderTouched.value && (k === 'zipline' || k === 'xbackbone')) folderName.value = t(`imports.kinds.${k}.name`)
}, { immediate: true })

function sourceUser(name: string) {
	if (!folderTouched.value && (kind.value === 'zipline' || kind.value === 'xbackbone')) folderName.value = t(`imports.${kind.value}.defaultFolder`, { user: name })
}

const sourceReady = computed(() => kind.value === 'zipline' ? !!zipline.value : kind.value === 'xbackbone' ? !!xbackbone.value : !!root.value)

const rootItems = computed(() => (capabilities.value?.roots ?? []).map(r => ({ label: r, value: r })))
const userItems = computed(() => users.value.map(u => ({ label: u.userName, value: u.id })))
const destinationItems = computed(() => [
	{ value: 'folder', label: t('imports.destinationFolder') },
	{ value: 'root', label: t('imports.destinationRoot') },
])

const busy = ref(false)
const error = ref<string | null>(null)

async function scan() {
	const source = kind.value
	if (!source) return
	busy.value = true
	error.value = null
	try {
		const { data: run } = await Api.createImport({
			body: {
				kind: source,
				folder: kind.value === 'folder' ? { root: root.value, path: path.value.trim() } : null,
				zipline: kind.value === 'zipline' ? zipline.value : null,
				xbackbone: kind.value === 'xbackbone' ? xbackbone.value : null,
				targetUserId: targetUserId.value,
				targetFolderName: destination.value === 'folder' ? (folderName.value.trim() || null) : null,
			},
		})
		await navigateTo(`/settings/imports/${run.id}`)
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		busy.value = false
	}
}
</script>
