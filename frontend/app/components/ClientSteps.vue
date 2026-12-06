<template>
	<ol class="list-decimal ps-5 space-y-1 text-toned">
		<li v-for="n in info.steps" :key="n">
			{{ t(`clients.${client}.steps.${n}`) }}
		</li>
	</ol>
</template>

<script setup lang="ts">
const props = defineProps<{ client: UploadClient }>()
const { t } = useI18n()
const info = computed(() => uploadClients.find(c => c.id === props.client)!)
</script>
