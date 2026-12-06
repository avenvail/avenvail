<template>
	<main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
		<AppLogo wordmark class="mb-8" />
		<UCard class="w-full max-w-md" data-testid="demo-public-page">
			<template #header>
				<h1 class="text-section text-highlighted">
					{{ t('demo.publicPage.title') }}
				</h1>
			</template>
			<div class="space-y-4">
				<p class="text-muted">
					{{ t('demo.publicPage.body') }}
				</p>
				<div class="flex flex-wrap gap-2">
					<UButton to="/" icon="i-lucide-arrow-left">
						{{ t('demo.publicPage.back') }}
					</UButton>
					<UButton :to="`${docsUrl}/getting-started/installation`" target="_blank" color="neutral" variant="outline" trailing-icon="i-lucide-arrow-up-right">
						{{ t('demo.publicPage.install') }}
					</UButton>
				</div>
			</div>
		</UCard>
	</main>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { docsUrl } = useRuntimeConfig().public
</script>
