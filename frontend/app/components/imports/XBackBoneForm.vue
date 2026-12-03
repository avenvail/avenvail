<template>
	<div class="space-y-6" data-testid="xbackbone-form">
		<UFormField :label="t('imports.xbackbone.databaseLabel')" name="databaseType">
			<URadioGroup v-model="database.type" :items="databaseItems" variant="card" orientation="horizontal" :ui="{ fieldset: 'grid sm:grid-cols-2 gap-2' }" />
		</UFormField>
		<div v-if="database.type === 'sqlite'" class="space-y-4">
			<div class="grid sm:grid-cols-2 gap-4">
				<UFormField :label="t('imports.rootLabel')" name="databaseRoot">
					<USelect v-model="database.root" :items="rootItems" class="w-full" />
				</UFormField>
				<UFormField :label="t('imports.xbackbone.databasePathLabel')" name="databasePath" required>
					<UInput v-model="database.path" :placeholder="t('imports.xbackbone.databasePathPlaceholder')" class="w-full font-mono" autocomplete="off" spellcheck="false" data-testid="xbackbone-database-path" />
				</UFormField>
			</div>
			<p class="text-meta text-muted">
				{{ t('imports.xbackbone.snapshotHelp') }}
			</p>
		</div>
		<div v-else class="grid sm:grid-cols-2 gap-4">
			<UFormField :label="t('imports.xbackbone.hostLabel')" name="host" required>
				<UInput v-model="database.host" placeholder="mysql" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.xbackbone.portLabel')" name="port">
				<UInputNumber v-model="port" :min="1" :max="65535" :format-options="{ useGrouping: false }" class="w-full" />
			</UFormField>
			<UFormField :label="t('imports.xbackbone.nameLabel')" name="database" required>
				<UInput v-model="database.database" placeholder="xbackbone" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.xbackbone.userLabel')" name="user" required>
				<UInput v-model="database.user" class="w-full font-mono" autocomplete="off" spellcheck="false" />
			</UFormField>
			<UFormField :label="t('imports.xbackbone.passwordLabel')" :help="t('imports.xbackbone.passwordHelp')" name="password" class="sm:col-span-2">
				<UInput v-model="database.password" type="password" class="w-full font-mono" autocomplete="new-password" />
			</UFormField>
		</div>
		<div class="flex items-center gap-3">
			<UButton icon="i-lucide-database" color="neutral" variant="outline" :loading="reading" :disabled="!databaseReady" data-testid="xbackbone-read" @click="read">
				{{ t('imports.xbackbone.read') }}
			</UButton>
			<span v-if="summary" class="text-muted">{{ t('imports.xbackbone.databaseRead', { users: summary.users.length }, summary.users.length) }}</span>
		</div>
		<UAlert v-if="readError" color="error" variant="subtle" icon="i-lucide-circle-alert" :description="readError" data-testid="xbackbone-error" />

		<template v-if="summary">
			<UFormField :label="t('imports.xbackbone.xbUserLabel')" :help="t('imports.xbackbone.xbUserHelp')" name="xbackboneUser" required>
				<USelect v-model="userId" :items="userItems" class="w-full" data-testid="xbackbone-user" />
			</UFormField>

			<ImportsStorageFields
				v-model="storage"
				:roots="roots"
				:label="t('imports.xbackbone.storageLabel')"
				:local-help="t('imports.xbackbone.storageLocalHelp')"
				:path-placeholder="t('imports.xbackbone.localPathPlaceholder')"
				:prefix-help="t('imports.xbackbone.prefixHelp')"
			/>

			<UFormField :label="t('imports.visibility.label')" name="visibility">
				<URadioGroup v-model="visibility" :items="visibilityItems" variant="card" data-testid="xbackbone-visibility" />
			</UFormField>
			<UAlert color="neutral" variant="subtle" icon="i-lucide-lock" :description="t('imports.xbackbone.privateNote')" />

			<div v-if="visibility === 'links'" class="grid sm:grid-cols-[2fr_1fr] gap-4">
				<UFormField :label="t('imports.visibility.hostnamesLabel')" :help="t('imports.xbackbone.hostnamesHelp')" name="hostnames" required>
					<UInputTags v-model="hostnames" :placeholder="t('imports.visibility.hostnamesPlaceholder')" class="w-full" data-testid="xbackbone-hostnames" />
				</UFormField>
				<UFormField :label="t('imports.xbackbone.basePathLabel')" :help="t('imports.xbackbone.basePathHelp')" name="basePath">
					<UInput v-model="basePath" placeholder="/" class="w-full font-mono" autocomplete="off" spellcheck="false" />
				</UFormField>
			</div>
		</template>
	</div>
</template>

<script setup lang="ts">
export interface XBackBoneRequest {
	database: XBackBoneDatabaseRequest
	storage: ImportStorage
	userId: number
	visibility: ImportVisibility
	hostnames: string[]
	basePath: string
}

const props = defineProps<{ roots: string[] }>()
const model = defineModel<XBackBoneRequest | null>({ required: true })
const emit = defineEmits<{ user: [name: string] }>()
const { t } = useI18n()

const database = ref({
	type: (props.roots.length > 0 ? 'sqlite' : 'mysql') as 'sqlite' | 'mysql',
	root: props.roots[0] ?? '',
	path: '',
	host: '',
	port: 3306,
	database: 'xbackbone',
	user: '',
	password: '',
})
const port = computed({
	get: () => database.value.port,
	set: (value: number | null) => { database.value.port = value ?? 3306 },
})
const summary = ref<XBackBoneDatabaseSummary | null>(null)
const reading = ref(false)
const readError = ref<string | null>(null)
const userId = ref<number | undefined>()
const storage = ref<ImportStorage>(newImportStorage(props.roots))
const visibility = ref<ImportVisibility>('links')
const hostnames = ref<string[]>([])
const basePath = ref('')

const databaseItems = computed(() => [
	{ value: 'sqlite', label: t('imports.xbackbone.databaseSqlite'), description: t('imports.xbackbone.databaseSqliteHelp'), disabled: props.roots.length === 0 },
	{ value: 'mysql', label: t('imports.xbackbone.databaseMysql'), description: t('imports.xbackbone.databaseMysqlHelp') },
])
const rootItems = computed(() => props.roots.map(r => ({ label: r, value: r })))
const visibilityItems = computed(() => importVisibilityItems(t))
const userItems = computed(() => (summary.value?.users ?? []).map(u => ({
	value: u.id,
	label: t('imports.xbackbone.userItem', { name: u.username, uploads: u.uploads }, u.uploads),
})))

const databaseRequest = computed<XBackBoneDatabaseRequest>(() => {
	const d = database.value
	return d.type === 'sqlite'
		? { type: 'sqlite', root: d.root, path: d.path.trim(), host: null, port: null, database: null, user: null, password: null }
		: { type: 'mysql', root: null, path: null, host: d.host.trim(), port: d.port, database: d.database.trim(), user: d.user.trim(), password: d.password }
})
const databaseReady = computed(() => {
	const d = databaseRequest.value
	return d.type === 'sqlite' ? !!d.root && !!d.path : !!d.host && !!d.database && !!d.user
})

watch(databaseRequest, () => {
	summary.value = null
	readError.value = null
}, { deep: true })

async function read() {
	reading.value = true
	readError.value = null
	try {
		const result = await api<XBackBoneDatabaseSummary>('/api/v1/imports/xbackbone/inspect', { method: 'POST', body: databaseRequest.value })
		summary.value = result
		userId.value = [...result.users].sort((a, b) => b.uploads - a.uploads)[0]?.id
	}
	catch (e) {
		readError.value = problemMessage(e)
	}
	finally {
		reading.value = false
	}
}

watchEffect(() => {
	const user = summary.value?.users.find(u => u.id === userId.value)
	if (user) emit('user', user.username)
	const storageRequest = importStorageRequest(storage.value)
	model.value = summary.value && user && storageRequest && (visibility.value !== 'links' || hostnames.value.length > 0)
		? {
				database: databaseRequest.value,
				storage: storageRequest,
				userId: user.id,
				visibility: visibility.value,
				hostnames: hostnames.value,
				basePath: basePath.value.trim(),
			}
		: null
})
</script>
