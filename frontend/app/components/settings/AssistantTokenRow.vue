<template>
	<li class="p-3 flex flex-wrap items-center gap-x-4 gap-y-2">
		<div class="min-w-0 flex-1 space-y-1">
			<div class="flex items-center gap-2">
				<span class="font-medium truncate" :class="state === 'active' ? 'text-highlighted' : 'text-muted'">{{ token.name }}</span>
				<code class="text-code text-muted">{{ token.clientId ? token.identifier : `${token.identifier}…` }}</code>
				<UBadge size="sm" variant="subtle" :color="tokenStatus[state].color" :icon="tokenStatus[state].icon">
					{{ t(`common.status.${state}`) }}
				</UBadge>
			</div>
			<div class="flex flex-wrap gap-1">
				<UBadge v-for="s in token.scopes" :key="s" size="sm" color="neutral" variant="outline">
					{{ t(`assistants.scopes.${assistantScopeKey(s)}.label`) }}
				</UBadge>
			</div>
			<p class="text-meta text-muted tabular-nums">
				{{ t(token.clientId ? 'assistants.apps.meta' : 'tokens.meta', { created: formatDate(token.createdAt), lastUsed: formatDate(token.lastUsedAt) }) }}
				<template v-if="token.expiresAt">
					· {{ t('tokens.expires', { date: formatDate(token.expiresAt) }) }}
				</template>
			</p>
		</div>
		<UButton v-if="!token.revokedAt" size="sm" color="error" variant="ghost" icon="i-lucide-ban" @click="emit('revoke', token)">
			{{ t(token.clientId ? 'assistants.apps.disconnect' : 'common.revoke') }}
		</UButton>
	</li>
</template>

<script setup lang="ts">
const props = defineProps<{ token: AssistantToken }>()
const emit = defineEmits<{ revoke: [token: AssistantToken] }>()

const { t } = useI18n()

const state = computed<LinkState>(() => {
	if (props.token.revokedAt) return 'revoked'
	if (props.token.expiresAt && new Date(props.token.expiresAt) <= new Date()) return 'expired'
	return 'active'
})
</script>
