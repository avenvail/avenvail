<template>
	<div v-if="mail && notices.length" class="space-y-2 border-b border-default p-4" data-testid="workflow-mail">
		<UAlert
			v-for="notice in notices"
			:key="notice.id"
			:color="notice.color"
			variant="subtle"
			:icon="notice.icon"
			:title="notice.title"
			:description="notice.description"
			:data-testid="`mail-${notice.id}`"
		>
			<template v-if="notice.id !== 'problem'" #actions>
				<UButton v-if="notice.id === 'reset'" size="xs" color="neutral" variant="outline" :loading="busy" data-testid="mail-continue" @click="continueFromNow">
					{{ t('automations.mail.continue') }}
				</UButton>
				<UButton v-else-if="notice.id === 'paused'" size="xs" color="neutral" variant="outline" :to="`/automations/connections/${mail.connectionId}`" data-testid="mail-connection">
					{{ t('automations.mail.openConnection') }}
				</UButton>
				<template v-else>
					<UButton size="xs" color="neutral" variant="outline" :data-testid="`mail-show-${notice.id}`" @click="listOpen = true">
						{{ t('automations.mail.show') }}
					</UButton>
					<UButton size="xs" color="neutral" variant="outline" :data-testid="`mail-discard-${notice.id}`" @click="discarding = notice.id">
						{{ t('automations.mail.discard') }}
					</UButton>
				</template>
			</template>
		</UAlert>

		<AppConfirmDialog
			:open="discarding !== null"
			:title="t('automations.mail.discardTitle')"
			:description="t('automations.mail.discardHelp')"
			:confirm-label="t('automations.mail.discard')"
			:busy="busy"
			confirm-testid="mail-discard-confirm"
			@update:open="discarding = null"
			@confirm="discard"
		/>
	</div>
</template>

<script setup lang="ts">
import type { AlertProps } from '@nuxt/ui'

const props = defineProps<{ workflow: WorkflowItem, state: WorkflowMailState }>()
const { t } = useI18n()
const { mail, busy, discarding, listOpen, continueFromNow, discard } = props.state

interface Notice {
	id: 'reset' | 'paused' | 'problem' | 'held' | 'failed'
	color: AlertProps['color']
	icon: string
	title: string
	description: string
}

const notices = computed<Notice[]>(() => {
	if (!mail.value) return []
	const { waiting, failed, problem } = mail.value
	const result: Notice[] = []
	if (problem === 'mailbox_reset') {
		result.push({ id: 'reset', color: 'warning', icon: 'i-lucide-triangle-alert', title: t('automations.mail.resetTitle'), description: t('automations.mail.resetHelp') })
	}
	else if (problem === 'sign_in_paused') {
		result.push({ id: 'paused', color: 'error', icon: 'i-lucide-circle-pause', title: t('automations.mail.pausedTitle'), description: t('automations.mail.pausedHelp') })
	}
	else if (problem) {
		result.push({ id: 'problem', color: 'warning', icon: 'i-lucide-triangle-alert', title: t('automations.mail.problemTitle'), description: t('automations.mail.problemHelp', { reason: translateProblem({ code: problem }) }) })
	}
	if (waiting && !props.workflow.enabled) {
		result.push({ id: 'held', color: 'neutral', icon: 'i-lucide-mail', title: t('automations.mail.heldTitle', { n: waiting }, waiting), description: t('automations.mail.heldHelp') })
	}
	if (failed) {
		result.push({ id: 'failed', color: 'warning', icon: 'i-lucide-mail-warning', title: t('automations.mail.failedTitle', { n: failed }, failed), description: t('automations.mail.failedHelp') })
	}
	return result
})
</script>
