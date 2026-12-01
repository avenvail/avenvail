<script setup lang="ts">
defineProps<{ schema: SettingSchema, names: string[], path: string, required?: boolean }>()
const model = defineModel<unknown>()
</script>

<template>
  <AutomationsFieldsCollection v-model="model" :schema="schema" :names="names" :path="path" :required="required" inline data-testid="structured-output" />
</template>
