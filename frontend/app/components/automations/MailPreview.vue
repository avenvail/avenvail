<template>
	<UModal v-model:open="open" :title="t('automations.mail.preview.title')" :description="t('automations.mail.preview.help')" :ui="{ content: 'sm:max-w-2xl' }">
		<template #body>
			<div v-if="loading && !emails" class="flex items-center justify-center gap-2 py-10 text-sm text-muted" role="status" data-testid="preview-loading">
				<UIcon name="i-lucide-loader-circle" class="size-5 motion-safe:animate-spin" />
				{{ t('automations.mail.preview.loading') }}
			</div>
			<UAlert v-else-if="error" color="error" variant="subtle" icon="i-lucide-triangle-alert" :title="t('automations.mail.preview.error')" :description="problemMessage(error)" data-testid="preview-error" />
			<UEmpty v-else-if="!emails?.length" icon="i-lucide-inbox" :title="t('automations.mail.preview.empty')" :description="t('automations.mail.preview.emptyHelp')" class="py-8" data-testid="preview-empty" />
			<div v-else class="space-y-3">
				<UAlert
					v-if="!possible"
					color="neutral"
					variant="subtle"
					icon="i-lucide-circle-check"
					:title="t('automations.mail.preview.none')"
					:description="t('automations.mail.preview.noneHelp', { n: emails.length })"
					data-testid="preview-none"
				/>
				<p v-else class="text-sm text-muted" data-testid="preview-summary">
					{{ t('automations.mail.preview.summary', { matching, n: emails.length }) }}
				</p>
				<ul class="divide-y divide-default" data-testid="preview-list">
					<li v-for="email in emails" :key="email.id" class="flex items-start gap-3 py-3" data-testid="preview-email" :data-matches="email.matches">
						<UIcon :name="looks(email).icon" class="size-4 mt-0.5 shrink-0" :class="looks(email).class" :aria-label="looks(email).label" role="img" />
						<div class="min-w-0 flex-1 text-sm">
							<p class="truncate text-highlighted font-medium" :title="email.subject">
								{{ email.subject || t('automations.mail.noSubject') }}
							</p>
							<p class="flex min-w-0 items-center gap-x-1.5 text-muted max-sm:flex-wrap">
								<span v-if="email.from" class="truncate max-sm:basis-full" :title="email.from">{{ email.fromName ? `${email.fromName} <${email.from}>` : email.from }}</span>
								<template v-if="email.receivedAt">
									<span v-if="email.from" class="max-sm:hidden" aria-hidden="true">·</span>
									<AppTime :value="email.receivedAt" class="shrink-0 tabular-nums" />
								</template>
								<span v-if="email.attachments" class="inline-flex shrink-0 items-center gap-0.5 tabular-nums" :title="t('automations.mail.preview.attachments', { n: email.attachments }, email.attachments)">
									<UIcon name="i-lucide-paperclip" class="size-3.5" aria-hidden="true" />
									<span aria-hidden="true">{{ email.attachments }}</span>
									<span class="sr-only">{{ t('automations.mail.preview.attachments', { n: email.attachments }, email.attachments) }}</span>
								</span>
							</p>
							<p v-for="reason in reasons(email)" :key="reason" class="text-meta text-muted" data-testid="preview-reason">
								{{ reason }}
							</p>
						</div>
						<UButton
							v-if="email.problem !== 'unreadable' && email.problem !== 'too_large'"
							size="xs"
							color="neutral"
							variant="outline"
							icon="i-lucide-flask-conical"
							class="shrink-0"
							:aria-label="t('automations.mail.preview.test')"
							data-testid="preview-test"
							@click="emit('test', email)"
						>
							<span class="max-sm:hidden">{{ t('automations.mail.preview.test') }}</span>
						</UButton>
					</li>
				</ul>
			</div>
		</template>
		<template #footer>
			<div class="flex justify-end gap-2 w-full">
				<UButton color="neutral" variant="outline" icon="i-lucide-refresh-cw" :loading="loading" data-testid="preview-reload" @click="load">
					{{ t('automations.mail.preview.reload') }}
				</UButton>
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.close') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ workflowId: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ test: [email: Api.PreviewedEmailItem] }>()
const { t } = useI18n()

const emails = ref<Api.PreviewedEmailItem[] | null>(null)
const error = ref<unknown>(null)
const loading = ref(false)
let request: AbortController | null = null

const matching = computed(() => emails.value?.filter(e => e.matches).length ?? 0)
const possible = computed(() => emails.value?.some(e => e.matches !== false))

async function load() {
	request?.abort()
	const current = request = new AbortController()
	loading.value = true
	try {
		const { data } = await Api.previewWorkflowMail({ path: { id: props.workflowId }, signal: current.signal })
		if (current.signal.aborted) return
		emails.value = data.items
		error.value = null
	}
	catch (e) {
		if (!current.signal.aborted) error.value = e
	}
	finally {
		if (request === current) loading.value = false
	}
}

watch(open, (value) => {
	if (value) {
		emails.value = null
		error.value = null
		load()
	}
	else {
		request?.abort()
	}
}, { immediate: true })
onBeforeUnmount(() => request?.abort())

function looks(email: Api.PreviewedEmailItem) {
	if (email.matches) return { icon: 'i-lucide-circle-check', class: 'text-success', label: t('automations.mail.preview.match') }
	if (email.matches === null) return { icon: 'i-lucide-circle-help', class: 'text-warning', label: t('automations.mail.preview.unknown') }
	return { icon: 'i-lucide-circle-minus', class: 'text-dimmed', label: t('automations.mail.preview.noMatch') }
}

function reasons(email: Api.PreviewedEmailItem) {
	const named = (filters: Api.PreviewedEmailItem['passed']) => filters.map(f => t(`automations.mail.preview.filters.${f}`)).join(', ')
	const result = []
	if (email.problem) result.push(t(`automations.mail.preview.problems.${email.problem}`))
	if (email.problem === 'unreadable') return result
	if (email.missed.length) result.push(t('automations.mail.preview.missed', { filters: named(email.missed) }))
	if (email.passed.length) result.push(t('automations.mail.preview.passed', { filters: named(email.passed) }))
	if (email.matches === null) result.push(t('automations.mail.preview.unknownHelp'))
	return result.length ? result : [t('automations.mail.preview.everyEmail')]
}
</script>
