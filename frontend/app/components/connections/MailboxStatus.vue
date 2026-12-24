<template>
	<UAlert v-if="error && !mailbox" color="error" variant="subtle" :title="t('automations.mail.statusError')" :description="problemMessage(error)" />
	<div v-else-if="mailbox" class="space-y-3 text-sm">
		<div class="flex items-start gap-2" role="status">
			<UIcon :name="summary.icon" class="size-4 mt-0.5 shrink-0" :class="summary.class" />
			<div class="min-w-0">
				<p class="text-highlighted" data-testid="mailbox-summary">
					{{ summary.title }}
				</p>
				<p v-if="summary.help" class="text-muted">
					{{ summary.help }}
				</p>
			</div>
		</div>
		<AutomationsMailTimes v-if="reading" :last="mailbox.lastCheckedAt" :next="mailbox.nextCheckAt" :problem="!!mailbox.problem" />
		<UButton
			v-if="reading && mailbox.problem !== 'sign_in_paused'"
			size="sm"
			color="neutral"
			variant="outline"
			icon="i-lucide-refresh-cw"
			:loading="busy || mailbox.checking"
			data-testid="mailbox-check"
			@click="check"
		>
			{{ t('automations.mail.check') }}
		</UButton>
		<ul v-if="mailbox.workflows.length" class="divide-y divide-default border border-default rounded-lg" :aria-label="t('automations.mail.readers')">
			<li v-for="w in mailbox.workflows" :key="w.workflowId" class="px-3 py-2" data-testid="mailbox-workflow">
				<div class="flex items-center gap-2">
					<UIcon name="i-lucide-workflow" class="size-4 shrink-0 text-muted" />
					<NuxtLink :to="`/automations/${w.workflowId}`" class="text-highlighted hover:underline flex-1 truncate">
						{{ w.name }}
					</NuxtLink>
					<span class="text-meta text-muted truncate">{{ w.folder ?? t('automations.mail.folderHeld') }}</span>
					<span v-if="w.waiting || w.failed" class="text-meta text-muted shrink-0 tabular-nums">· {{ t('automations.mail.counts', { waiting: w.waiting, failed: w.failed }) }}</span>
				</div>
				<p v-if="w.problem" class="ps-6 text-warning">
					{{ translateProblem({ code: w.problem }) }}
				</p>
			</li>
		</ul>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ connectionId: string, testedAt?: string }>()
const { t } = useI18n()
const notifyError = useErrorToast()

const mailbox = ref<Api.MailboxStatus | null>(null)
const error = ref<unknown>(null)
const busy = ref(false)
const reading = computed(() => !!mailbox.value?.workflows.some(w => w.folder !== null && w.problem !== 'mailbox_reset'))
const stopped = computed(() => !!mailbox.value?.workflows.some(w => w.problem === 'mailbox_reset'))
let latest = 0

async function load() {
	const request = ++latest
	try {
		const { data } = await Api.getConnectionMailbox({ path: { id: props.connectionId } })
		if (request !== latest) return
		mailbox.value = data
		error.value = null
	}
	catch (e) {
		if (request === latest) error.value = e
	}
}

async function check() {
	busy.value = true
	try {
		const { data } = await Api.checkConnectionMailbox({ path: { id: props.connectionId } })
		latest++
		mailbox.value = data
		error.value = null
	}
	catch (e) {
		notifyError(t('automations.mail.checkError'), e)
		load()
	}
	finally {
		busy.value = false
	}
}

const summary = computed(() => {
	const { problem, checking, lastCheckedAt } = mailbox.value!
	if (!reading.value && stopped.value) return { icon: 'i-lucide-circle-pause', class: 'text-warning', title: t('automations.mail.resetTitle'), help: t('automations.mail.allStopped') }
	if (!reading.value) return { icon: 'i-lucide-moon', class: 'text-muted', title: t('automations.mail.noReaders') }
	if (problem === 'sign_in_paused') return { icon: 'i-lucide-circle-pause', class: 'text-error', title: t('automations.mail.signInPaused') }
	if (problem) return { icon: 'i-lucide-triangle-alert', class: 'text-warning', title: t('automations.mail.problemTitle'), help: translateProblem({ code: problem }) }
	if (checking) return { icon: 'i-lucide-loader-circle', class: 'text-muted motion-safe:animate-spin', title: t('automations.mail.checking') }
	if (!lastCheckedAt) return { icon: 'i-lucide-clock', class: 'text-muted', title: t('automations.mail.firstCheck') }
	return { icon: 'i-lucide-circle-check', class: 'text-success', title: t('automations.mail.connected') }
})

watch(() => props.testedAt, load, { immediate: true })
useVisiblePoll(load, 30_000, () => !mailbox.value?.checking)
useVisiblePoll(load, 2000, () => !!mailbox.value?.checking)
</script>
