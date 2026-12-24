<template>
	<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-sm">
		<dt class="text-muted">
			{{ problem ? t('automations.mail.lastGoodCheck') : t('automations.mail.lastCheck') }}
		</dt>
		<dd class="text-highlighted" data-testid="mail-last-check">
			<AppTime :value="last" format="relative" />
		</dd>
		<dt class="text-muted">
			{{ t('automations.mail.nextCheck') }}
		</dt>
		<dd class="text-highlighted" data-testid="mail-next-check">
			<template v-if="!next">
				{{ t('automations.mail.notPlanned') }}
			</template>
			<template v-else-if="Date.parse(next) <= now">
				{{ t('automations.mail.soon') }}
			</template>
			<AppTime v-else :value="next" format="relative" />
		</dd>
		<slot />
	</dl>
</template>

<script setup lang="ts">
defineProps<{ last: string | null, next: string | null, problem?: boolean }>()
const { t } = useI18n()
const now = useNow()
</script>
