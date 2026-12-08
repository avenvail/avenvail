<template>
	<section class="border border-default rounded-md" data-testid="proxy-overview">
		<div class="flex flex-col gap-3 px-4 py-4 sm:flex-row sm:items-start sm:gap-4">
			<UIcon name="i-lucide-shield-check" class="size-5 shrink-0 text-muted mt-0.5" />
			<div class="min-w-0 flex-1 space-y-1">
				<div class="flex flex-wrap items-center gap-2">
					<h2 class="text-subsection text-highlighted">
						{{ t('authentication.proxy.title') }}
					</h2>
					<UBadge :color="config.enabled ? 'success' : 'neutral'" variant="subtle" data-testid="proxy-status">
						{{ config.enabled ? t('authentication.proxy.enabled') : t('authentication.proxy.disabled') }}
					</UBadge>
				</div>
				<p class="text-muted text-pretty">
					{{ t('authentication.proxy.description') }}
				</p>
			</div>
			<UButton
				:to="docs('/self-hosting/proxy-sign-in')"
				target="_blank"
				color="neutral"
				variant="outline"
				size="sm"
				trailing-icon="i-lucide-arrow-up-right"
				class="self-start"
			>
				{{ t('authentication.proxy.guide') }}
			</UButton>
		</div>

		<template v-if="config.enabled">
			<dl class="grid gap-x-6 gap-y-3 border-t border-default px-4 py-4 sm:grid-cols-[10rem_1fr] sm:items-center" data-testid="proxy-summary">
				<dt class="text-muted">
					{{ t('authentication.proxy.thisRequest') }}
				</dt>
				<dd class="flex items-center gap-2" data-testid="proxy-this-request">
					<UIcon :name="config.fromTrustedProxy ? 'i-lucide-circle-check' : 'i-lucide-circle-alert'" :class="config.fromTrustedProxy ? 'text-success' : 'text-warning'" class="size-4 shrink-0" />
					<span>{{ requestSummary }}</span>
				</dd>
				<template v-if="config.peerAddress">
					<dt class="text-muted">
						{{ t('authentication.proxy.peerAddress') }}
					</dt>
					<dd class="font-mono break-all">
						{{ config.peerAddress }}
					</dd>
				</template>
				<dt class="text-muted">
					{{ t('authentication.proxy.trustedProxies') }}
				</dt>
				<dd class="font-mono break-all">
					{{ config.trustedProxies.join(', ') }}
				</dd>
				<dt class="text-muted">
					{{ t('authentication.proxy.userHeader') }}
				</dt>
				<dd class="font-mono break-all">
					{{ config.userHeader }}
				</dd>
				<template v-if="config.groupsHeader">
					<dt class="text-muted">
						{{ t('authentication.proxy.groupsHeader') }}
					</dt>
					<dd class="font-mono break-all">
						{{ config.groupsHeader }}
					</dd>
				</template>
				<dt class="text-muted">
					{{ t('authentication.proxy.newUsers') }}
				</dt>
				<dd>{{ config.autoCreateUsers ? t('authentication.proxy.autoCreate') : t('authentication.proxy.noAutoCreate') }}</dd>
				<template v-if="config.allowedGroups.length">
					<dt class="text-muted">
						{{ t('authentication.proxy.allowedGroups') }}
					</dt>
					<dd class="break-all">
						{{ config.allowedGroups.join(', ') }}
					</dd>
				</template>
				<template v-if="config.adminGroups.length">
					<dt class="text-muted">
						{{ t('authentication.proxy.adminGroups') }}
					</dt>
					<dd class="break-all">
						{{ config.adminGroups.join(', ') }}
					</dd>
				</template>
				<template v-if="config.logoutUrl">
					<dt class="text-muted">
						{{ t('authentication.proxy.logoutUrl') }}
					</dt>
					<dd class="break-all">
						{{ config.logoutUrl }}
					</dd>
				</template>
				<dt class="text-muted">
					{{ t('authentication.proxy.passwordLogin') }}
				</dt>
				<dd>{{ config.disablePasswordLogin ? t('authentication.proxy.passwordLoginOff') : t('authentication.proxy.passwordLoginOn') }}</dd>
			</dl>
			<p class="border-t border-default px-4 py-3 text-meta text-muted text-pretty">
				{{ t('authentication.proxy.managedNote') }}
			</p>
		</template>

		<template v-else>
			<p class="border-t border-default px-4 py-3 text-muted text-pretty">
				{{ t('authentication.proxy.notConfigured') }}
			</p>
			<UCollapsible v-if="config.peerAddress" class="border-t border-default" :ui="{ content: 'px-4 pb-4' }">
				<UButton
					color="neutral"
					variant="link"
					trailing-icon="i-lucide-chevron-down"
					class="w-full justify-between px-4 py-3 group"
					:ui="{ trailingIcon: 'group-data-[state=open]:rotate-180 transition-transform' }"
					data-testid="proxy-details-toggle"
				>
					{{ t('authentication.proxy.details') }}
				</UButton>
				<template #content>
					<UFormField :label="t('authentication.proxy.peerAddress')" :help="t('authentication.proxy.peerAddressHelp')">
						<AppCopyField :value="config.peerAddress" :label="t('authentication.proxy.peerAddress')" :copy-label="t('authentication.proxy.copyPeerAddress')" testid="proxy-peer-address" />
					</UFormField>
				</template>
			</UCollapsible>
		</template>
	</section>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

const props = defineProps<{ config: Api.ProxyConfiguration }>()
const { t } = useI18n()
const docs = useDocs()

const requestSummary = computed(() => {
	if (!props.config.fromTrustedProxy) return t('authentication.proxy.notViaProxy')
	return props.config.headerUser
		? t('authentication.proxy.viaProxyAs', { user: props.config.headerUser })
		: t('authentication.proxy.viaProxy')
})
</script>
