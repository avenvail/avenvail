<script setup lang="ts">
const props = defineProps<{ title: string, submitLabel: string, initial?: string, error?: string | null, busy?: boolean }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ submit: [name: string] }>()

const { t } = useI18n()
const name = ref('')
watch(open, (v) => { if (v) name.value = props.initial ?? '' })
</script>

<template>
  <UModal v-model:open="open" :title="title">
    <template #body>
      <form id="folder-name-form" class="space-y-2" @submit.prevent="name.trim() && emit('submit', name)">
        <UFormField :label="t('folders.name')" :error="error ?? undefined">
          <UInput v-model="name" autofocus maxlength="255" class="w-full" />
        </UFormField>
      </form>
    </template>
    <template #footer>
      <div class="flex w-full justify-end gap-2">
        <UButton color="neutral" variant="ghost" @click="open = false">
          {{ t('common.cancel') }}
        </UButton>
        <UButton type="submit" form="folder-name-form" :loading="busy" :disabled="!name.trim()">
          {{ submitLabel }}
        </UButton>
      </div>
    </template>
  </UModal>
</template>
