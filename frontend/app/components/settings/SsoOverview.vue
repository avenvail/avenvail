<template>
	<section class="border border-default rounded-md" data-testid="sso-overview">
		<div class="flex flex-col gap-3 px-4 py-4 sm:flex-row sm:items-start sm:gap-4">
			<UIcon name="i-lucide-key-round" class="size-5 shrink-0 text-muted mt-0.5" />
			<div class="min-w-0 flex-1 space-y-1">
				<div class="flex flex-wrap items-center gap-2">
					<h2 class="text-subsection text-highlighted">
						{{ t('authentication.sso.title') }}
					</h2>
					<UBadge :color="config.enabled ? 'success' : 'neutral'" variant="subtle" data-testid="sso-status">
						{{ config.enabled ? t('authentication.sso.enabled') : t('authentication.sso.disabled') }}
					</UBadge>
				</div>
				<p class="text-muted text-pretty">
					{{ t('authentication.sso.description') }}
				</p>
			</div>
			<UButton
				:to="docs('/self-hosting/single-sign-on')"
				target="_blank"
				color="neutral"
				variant="outline"
				size="sm"
				trailing-icon="i-lucide-arrow-up-right"
				class="self-start"
			>
				{{ t('authentication.sso.guide') }}
			</UButton>
		</div>

		<template v-if="config.enabled">
			<dl class="grid gap-x-6 gap-y-3 border-t border-default px-4 py-4 sm:grid-cols-[10rem_1fr] sm:items-center" data-testid="sso-summary">
				<dt class="text-muted">
					{{ t('authentication.sso.status') }}
				</dt>
				<dd>{{ t('authentication.sso.enabled') }}</dd>
				<dt class="text-muted">
					{{ t('authentication.sso.provider') }}
				</dt>
				<dd>{{ config.displayName }}</dd>
				<dt class="text-muted">
					{{ t('authentication.sso.redirectUri') }}
				</dt>
				<dd class="min-w-0">
					<AppCopyField :value="config.callbackUrl" :label="t('authentication.sso.redirectUri')" :copy-label="t('authentication.sso.copyRedirectUri')" testid="sso-redirect-uri" />
				</dd>
				<template v-if="config.issuer">
					<dt class="text-muted">
						{{ t('authentication.sso.issuer') }}
					</dt>
					<dd class="min-w-0 break-all">
						{{ config.issuer }}
					</dd>
				</template>
			</dl>
			<p class="border-t border-default px-4 py-3 text-meta text-muted text-pretty">
				{{ t('authentication.sso.managedNote') }}
			</p>
		</template>

		<template v-else>
			<p class="border-t border-default px-4 py-3 text-muted text-pretty">
				{{ t('authentication.sso.notConfigured') }}
			</p>
			<UCollapsible class="border-t border-default" :ui="{ content: 'px-4 pb-4' }">
				<UButton
					color="neutral"
					variant="link"
					trailing-icon="i-lucide-chevron-down"
					class="w-full justify-between px-4 py-3 group"
					:ui="{ trailingIcon: 'group-data-[state=open]:rotate-180 transition-transform' }"
					data-testid="sso-details-toggle"
				>
					{{ t('authentication.sso.details') }}
				</UButton>
				<template #content>
					<UFormField :label="t('authentication.sso.redirectUri')" :help="t('authentication.sso.redirectUriHelp')">
						<AppCopyField :value="config.callbackUrl" :label="t('authentication.sso.redirectUri')" :copy-label="t('authentication.sso.copyRedirectUri')" testid="sso-redirect-uri" />
					</UFormField>
				</template>
			</UCollapsible>
		</template>
	</section>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ config: Api.SsoConfiguration }>()
const { t } = useI18n()
const docs = useDocs()
</script>
