<template>
	<UModal v-model:open="open" :title="t('automations.test.title')" :description="t(needsFile ? 'automations.test.help' : sampleEmail ? 'automations.test.helpEmail' : 'automations.test.helpNoFile')">
		<template #body>
			<form id="workflow-test" class="space-y-4" @submit.prevent="submit">
				<UFormField v-if="needsFile || sampleEmail" :label="t(sampleEmail ? 'automations.test.email' : 'automations.test.file')" :help="sampleEmail ? t('automations.test.emailHelp') : undefined" :required="needsFile">
					<template #hint>
						<AppDocsLink path="/automations/testing" />
					</template>
					<USelectMenu
						v-model="fileId"
						v-model:search-term="search"
						:items="fileItems"
						value-key="value"
						:loading="loading"
						ignore-filter
						:placeholder="t('automations.test.chooseFile')"
						class="w-full"
						data-testid="test-file"
					>
						<template v-if="invalid" #empty>
							<span class="text-error">{{ invalid }}</span>
						</template>
					</USelectMenu>
					<UButton v-if="sampleEmail" color="neutral" variant="link" size="sm" icon="i-lucide-inbox" class="px-0 mt-1" data-testid="test-browse-mailbox" @click="emit('browse')">
						{{ t('automations.test.browseMailbox') }}
					</UButton>
				</UFormField>
				<UFormField v-if="sampleBody" :label="t('automations.test.body')" :help="t('automations.test.bodyHelp')">
					<UTextarea v-model="body" :rows="5" autoresize :maxrows="14" class="w-full" :ui="{ base: 'font-mono text-code' }" placeholder="{ &quot;name&quot;: &quot;value&quot; }" data-testid="test-body" />
				</UFormField>
				<UFormField v-if="needsTag" :label="t('automations.test.tag')" :help="t('automations.test.tagHelp')" required>
					<USelectMenu v-model="tagId" :items="tagItems" value-key="value" :placeholder="t('automations.values.chooseTag')" class="w-full" data-testid="test-tag" />
				</UFormField>
				<p v-if="minimalHistory" class="text-sm text-muted" data-testid="test-minimal-history">
					{{ t('automations.test.minimalHistory') }}
				</p>
				<div v-if="external?.processing || external?.mutations" class="space-y-3 border-t border-default pt-4">
					<p class="text-sm text-muted">
						{{ t('automations.test.externalHelp') }}
					</p>
					<USwitch
						v-if="external.mutations"
						v-model="allowMutations"
						:label="t('automations.test.externalMutations')"
						:description="t('automations.test.externalMutationsHelp')"
						data-testid="test-external-mutations"
					/>
					<USwitch
						v-if="external.processing"
						v-model="allowProcessing"
						:label="t('automations.test.externalProcessing')"
						:description="t('automations.test.externalProcessingHelp')"
						data-testid="test-external-processing"
					/>
				</div>
			</form>
		</template>
		<template #footer>
			<div class="flex justify-end gap-2 w-full">
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.cancel') }}
				</UButton>
				<UButton type="submit" form="workflow-test" icon="i-lucide-flask-conical" :loading="busy" :disabled="!ready" data-testid="test-start">
					{{ t('automations.test.start') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = withDefaults(defineProps<{
	needsTag: boolean
	needsFile?: boolean
	sampleBody?: boolean
	sampleEmail?: boolean
	/** An email picked from the mailbox. */
	mailboxEmail?: Api.PreviewedEmailItem | null
	minimalHistory?: boolean
	busy: boolean
	external?: { processing: boolean, mutations: boolean }
}>(), { needsFile: true, sampleBody: false, sampleEmail: false, mailboxEmail: null, minimalHistory: false })
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ start: [fileId: string | null, tagId: string | null, switches: { externalProcessing: boolean, externalMutations: boolean }, body?: unknown, email?: string], browse: [] }>()

const { t, te } = useI18n()
const { tags, refresh: refreshTags, loaded: tagsLoaded } = useTags()

const allowProcessing = ref(false)
const allowMutations = ref(false)
const sample = 'sample'
const mailbox = 'mailbox'
const firstChoice = () => props.mailboxEmail ? mailbox : props.sampleEmail ? sample : undefined
const fileId = ref<string | undefined>(firstChoice())
const tagId = ref<string | undefined>()
const search = ref('')
const files = ref<FileItem[]>([])
const loading = ref(false)
const invalid = ref<string | null>(null)
const body = ref('')

async function find() {
	loading.value = true
	try {
		files.value = (await Api.listFiles({ query: { q: (props.sampleEmail ? `type:document eml ${search.value}` : search.value) || undefined, sort: hasSearchWords(search.value) ? 'best' : undefined, limit: 20 } })).data.items
		invalid.value = null
	}
	catch (e) {
		files.value = []
		const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
		invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
	}
	finally {
		loading.value = false
	}
}

let timer: ReturnType<typeof setTimeout> | null = null
watch(search, () => {
	if (timer) clearTimeout(timer)
	timer = setTimeout(find, 250)
})

// A file chosen for one kind of trigger doesn't fit the other.
watch(() => props.sampleEmail, () => {
	fileId.value = firstChoice()
	files.value = []
})
watch(() => props.mailboxEmail, (email) => {
	if (email || fileId.value === mailbox) fileId.value = firstChoice()
})

watch(open, (value) => {
	if (!value) return
	allowProcessing.value = false
	allowMutations.value = false
	if (props.needsFile || props.sampleEmail) find()
	if (props.needsTag && !tagsLoaded.value) refreshTags().catch(() => {})
}, { immediate: true })

const fileItems = computed(() => [
	...(props.sampleEmail && props.mailboxEmail ? [{ label: props.mailboxEmail.subject || t('automations.mail.noSubject'), value: mailbox, icon: 'i-lucide-inbox' }] : []),
	...(props.sampleEmail ? [{ label: t('automations.test.sampleEmail'), value: sample, icon: 'i-lucide-flask-conical' }] : []),
	...files.value.filter(f => !props.sampleEmail || f.mimeType === 'message/rfc822').map(f => ({ label: f.name, value: f.id, icon: fileIcon(f.mimeType) })),
])
const tagItems = computed(() => tags.value.map(tag => ({ label: tag.name, value: tag.id })))
const ready = computed(() => (!props.needsFile || !!fileId.value) && (!props.needsTag || !!tagId.value))

function submit() {
	if (!ready.value) return
	const switches = { externalProcessing: allowProcessing.value, externalMutations: allowMutations.value }
	const chosen = (props.needsFile || props.sampleEmail) && fileId.value !== sample && fileId.value !== mailbox ? fileId.value : undefined
	emit('start', chosen ?? null, tagId.value ?? null, switches, props.sampleBody ? sampleValue(body.value) : undefined, fileId.value === mailbox ? props.mailboxEmail?.id : undefined)
}
</script>
