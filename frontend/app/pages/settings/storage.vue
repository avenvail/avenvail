<template>
	<section class="space-y-4">
		<AppSectionHeader :title="t('storage.title')" :description="t('storage.intro')" />
		<StorageCheck :info="info ?? null" />
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ admin: true })

const { t } = useI18n()
const { data: info } = await useAsyncData('instance', () => Api.getInstance().then(r => r.data))
</script>
