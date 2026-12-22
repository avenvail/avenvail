<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('about.title')" :description="t('about.intro')" />
		<dl class="divide-y divide-default border border-default rounded-md" data-testid="about">
			<div class="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
				<dt class="text-muted">
					{{ t('about.version') }}
				</dt>
				<dd class="font-medium text-highlighted tabular-nums">
					{{ info?.version ?? '–' }}
				</dd>
			</div>
			<div class="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
				<dt class="text-muted">
					{{ t('about.license') }}
				</dt>
				<dd>
					<ULink to="https://www.gnu.org/licenses/agpl-3.0.html" external target="_blank" class="font-medium">
						{{ t('about.licenseName') }}
					</ULink>
				</dd>
			</div>
			<div class="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
				<dt class="text-muted">
					{{ t('about.source') }}
				</dt>
				<dd>
					<UButton v-if="source" :to="source.url" external target="_blank" color="neutral" variant="outline" size="sm" icon="i-lucide-code" data-testid="about-source">
						{{ t('about.sourceLink') }}
					</UButton>
				</dd>
			</div>
		</dl>
		<SettingsUpdateCheck />
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const { data: info } = await useAsyncData('instance', () => Api.getInstance().then(r => r.data))
const { data: source } = useSourceCode()
</script>
