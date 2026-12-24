<template>
	<UModal v-model:open="listOpen" :title="t('automations.mail.list.title')" :description="t('automations.mail.list.help')">
		<template #body>
			<UAlert v-if="emailsError" color="error" variant="subtle" :title="t('automations.mail.list.loadError')" :description="problemMessage(emailsError)" />
			<div v-else-if="!emails" class="flex justify-center py-8">
				<UIcon name="i-lucide-loader-circle" class="size-5 text-muted motion-safe:animate-spin" :aria-label="t('automations.mail.list.loading')" />
			</div>
			<UEmpty v-else-if="!emails.length" icon="i-lucide-mail-check" :title="t('automations.mail.list.empty')" class="py-6" />
			<template v-else>
				<ul class="divide-y divide-default" data-testid="mail-list">
					<li v-for="email in emails" :key="email.id" class="flex items-start gap-3 py-3 first:pt-0" data-testid="mail-item">
						<UIcon :name="email.state === 'failed' ? 'i-lucide-mail-warning' : 'i-lucide-mail'" class="size-4 mt-0.5 shrink-0" :class="email.state === 'failed' ? 'text-warning' : 'text-muted'" />
						<div class="min-w-0 flex-1 text-sm">
							<p class="text-highlighted">
								{{ email.receivedAt ? t('automations.mail.list.received', { time: formatDate(email.receivedAt) }) : t('automations.mail.list.unknownDate') }}
								<span v-if="email.size" class="text-muted">· {{ formatBytes(email.size) }}</span>
							</p>
							<p v-if="email.errorCode" class="text-muted">
								{{ translateProblem({ code: email.errorCode, detail: email.errorMessage ?? undefined }) }}
							</p>
							<p v-if="email.state === 'waiting'" class="text-muted">
								{{ held ? t('automations.mail.list.held') : email.nextAttemptAt ? t('automations.mail.list.nextTry', { time: formatRelative(email.nextAttemptAt) }) : t('automations.mail.list.waiting') }}
							</p>
						</div>
						<div class="flex shrink-0 gap-1">
							<UButton v-if="email.state === 'failed' || email.nextAttemptAt" size="xs" color="neutral" variant="outline" :disabled="busy" data-testid="mail-retry" @click="retry(email.id)">
								{{ t('automations.mail.list.retry') }}
							</UButton>
							<UButton size="xs" color="neutral" variant="ghost" :disabled="busy" data-testid="mail-skip" @click="skip(email.id)">
								{{ t('automations.mail.list.skip') }}
							</UButton>
						</div>
					</li>
				</ul>
				<p v-if="total > emails.length" class="pt-3 text-meta text-muted">
					{{ t('automations.mail.list.limited', { n: emails.length, total }) }}
				</p>
			</template>
		</template>
		<template #footer>
			<div class="flex justify-end gap-2 w-full">
				<UButton v-if="(mail?.failed ?? 0) > 1" color="neutral" variant="outline" :loading="busy" data-testid="mail-retry-all" @click="retry()">
					{{ t('automations.mail.list.retryAll') }}
				</UButton>
				<UButton color="neutral" variant="ghost" @click="listOpen = false">
					{{ t('common.close') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
const props = defineProps<{ state: WorkflowMailState, held?: boolean }>()
const { t } = useI18n()
const { mail, busy, listOpen, emails, emailsError, retry, skip } = props.state
const total = computed(() => (mail.value?.waiting ?? 0) + (mail.value?.failed ?? 0))
</script>
