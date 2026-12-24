<template>
	<div class="space-y-3 text-sm" data-testid="mail-status">
		<p v-if="!active" class="text-muted" data-testid="mail-off">
			{{ unpublished && enabled ? t('automations.mail.publishFirst') : t('automations.mail.off') }}
		</p>
		<template v-else-if="mail">
			<div class="flex items-start gap-2" role="status">
				<UIcon :name="summary.icon" class="size-4 mt-0.5 shrink-0" :class="summary.class" />
				<div class="min-w-0">
					<p class="text-highlighted" data-testid="mail-summary">
						{{ summary.title }}
					</p>
					<p v-if="summary.help" class="text-muted" data-testid="mail-summary-help">
						{{ summary.help }}
					</p>
				</div>
			</div>
			<AutomationsMailTimes :last="mail.lastCheckedAt" :next="mail.nextCheckAt" :problem="!!mail.problem">
				<dt class="text-muted">
					{{ t('automations.mail.waiting') }}
				</dt>
				<dd class="text-highlighted tabular-nums" data-testid="mail-waiting">
					{{ mail.waiting }}
				</dd>
				<dt class="text-muted">
					{{ t('automations.mail.failed') }}
				</dt>
				<dd class="tabular-nums" :class="mail.failed ? 'text-warning' : 'text-highlighted'" data-testid="mail-failed-count">
					{{ mail.failed }}
				</dd>
			</AutomationsMailTimes>
		</template>
		<div class="flex flex-wrap gap-2">
			<UButton
				v-if="active"
				size="sm"
				color="neutral"
				variant="outline"
				icon="i-lucide-refresh-cw"
				:loading="busy || mail?.checking"
				:disabled="!checkable"
				data-testid="mail-check"
				@click="check"
			>
				{{ t('automations.mail.check') }}
			</UButton>
			<UButton size="sm" color="neutral" variant="outline" icon="i-lucide-list-checks" data-testid="mail-preview" @click="emit('preview')">
				{{ t('automations.mail.preview.action') }}
			</UButton>
			<UButton v-if="mail && mail.waiting + mail.failed > 0" size="sm" color="neutral" variant="ghost" data-testid="mail-show" @click="listOpen = true">
				{{ t('automations.mail.show') }}
			</UButton>
		</div>
		<p v-if="active && unpublished" class="text-muted">
			{{ t('automations.mail.unpublished') }}
		</p>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ active: boolean, enabled?: boolean, unpublished?: boolean, state: WorkflowMailState }>()
const emit = defineEmits<{ preview: [] }>()
const { t } = useI18n()
const now = useNow()
const { mail, busy, listOpen, check } = props.state

const checkable = computed(() => !!mail.value && mail.value.problem !== 'mailbox_reset' && mail.value.problem !== 'sign_in_paused')

const summary = computed(() => {
	const problem = mail.value?.problem
	if (problem === 'mailbox_reset') return { icon: 'i-lucide-circle-pause', class: 'text-warning', title: t('automations.mail.resetTitle'), help: t('automations.mail.stopped') }
	if (problem === 'sign_in_paused') return { icon: 'i-lucide-circle-pause', class: 'text-error', title: t('automations.mail.pausedTitle') }
	if (problem) return { icon: 'i-lucide-triangle-alert', class: 'text-warning', title: t('automations.mail.problemTitle'), help: translateProblem({ code: problem }) }
	if (mail.value?.checking) return { icon: 'i-lucide-loader-circle', class: 'text-muted motion-safe:animate-spin', title: t('automations.mail.checking') }
	if (!mail.value?.lastCheckedAt) return { icon: 'i-lucide-clock', class: 'text-muted', title: t('automations.mail.firstCheck') }
	return {
		icon: 'i-lucide-circle-check',
		class: 'text-success',
		title: t('automations.mail.connected'),
		help: mail.value.lastMatchAt ? t('automations.mail.lastMatch', { time: formatRelative(mail.value.lastMatchAt, now.value) }) : t('automations.mail.nothingMatched'),
	}
})
</script>
