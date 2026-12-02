<script setup lang="ts">
const props = defineProps<{
  fieldKey: string
  schema: SettingSchema
  typeId: string
  label: string
  help?: string
  placeholder?: string
  required?: boolean
  error?: string
  secretSet?: boolean
  cleared?: boolean
  setupUrl?: string | null
  connectionId?: string
  draft?: ConnectionDraft
}>()
const model = defineModel<unknown>()
const emit = defineEmits<{ clear: [], keep: [] }>()

const { t } = useI18n()
const { choiceLabel } = useConnections()
const reveal = ref(false)
const options = computed(() => props.schema['x-choices']?.length
  ? props.schema['x-choices'].map(c => ({ value: String(c.value), label: choiceLabel(props.typeId, props.fieldKey, c) }))
  : props.schema.enum ?? [])
const choice = computed({
  get: () => (model.value as string | undefined) ?? (props.schema.default as string | undefined),
  set: (v: string | undefined) => { model.value = v },
})
const id = useId()

const text = computed({
  get: () => model.value as string | undefined,
  set: (v: string | undefined) => { model.value = v },
})
const number = computed({
  get: () => model.value as number | undefined,
  set: (v: number | undefined) => { model.value = v ?? null },
})
</script>

<template>
  <UFormField
    :label="label"
    :help="help"
    :required="required"
    :error="error"
    :name="fieldKey"
    :data-testid="`connection-setting-${fieldKey}`"
  >
    <template v-if="setupUrl" #hint>
      <ULink :to="setupUrl" target="_blank" class="inline-flex items-center gap-0.5 text-meta text-muted hover:text-highlighted" data-testid="connection-setup-link">
        {{ t('connections.getKey') }}<UIcon name="i-lucide-arrow-up-right" class="size-3" />
      </ULink>
    </template>
    <template v-if="schema['x-secret']">
      <div class="flex items-start gap-2">
        <UTextarea
          v-if="schema['x-multiline']"
          :id="id"
          v-model="text"
          :placeholder="placeholder"
          :maxlength="schema.maxLength"
          autoresize
          :rows="2"
          autocomplete="off"
          spellcheck="false"
          class="w-full font-mono"
        />
        <UInput
          v-else
          :id="id"
          v-model="text"
          :type="reveal ? 'text' : 'password'"
          :placeholder="placeholder"
          :maxlength="schema.maxLength"
          autocomplete="off"
          spellcheck="false"
          class="w-full"
          :ui="{ trailing: 'pe-1' }"
        >
          <template v-if="text" #trailing>
            <UButton
              color="neutral"
              variant="link"
              size="sm"
              :icon="reveal ? 'i-lucide-eye-off' : 'i-lucide-eye'"
              :aria-label="reveal ? t('connections.hideSecret') : t('connections.showSecret')"
              :aria-pressed="reveal"
              @click="reveal = !reveal"
            />
          </template>
        </UInput>
        <UButton v-if="secretSet && !required" color="neutral" variant="ghost" size="sm" :label="t('connections.secretClear')" @click="emit('clear')" />
      </div>
      <p v-if="cleared" class="mt-1 text-sm text-muted flex items-center gap-2">
        {{ t('connections.secretCleared') }}
        <UButton size="xs" color="neutral" variant="link" class="px-0" :label="t('connections.secretUndo')" @click="emit('keep')" />
      </p>
    </template>
    <AiModelPicker
      v-else-if="schema['x-editor'] === 'ai-model' || schema['x-editor'] === 'ai-decision-model' || schema['x-editor'] === 'ai-extraction-model'"
      :id="id"
      v-model="text"
      :connection-id="draft ? undefined : connectionId"
      :draft="draft"
      :placeholder="placeholder"
      :kind="schema['x-editor'] === 'ai-decision-model' ? 'decision' : schema['x-editor'] === 'ai-extraction-model' ? 'extraction' : 'language'"
    />
    <USelect v-else-if="schema.enum" :id="id" v-model="choice" :items="options" class="w-full" />
    <USwitch v-else-if="schema['x-type'] === 'boolean'" :id="id" :model-value="(model as boolean | undefined) ?? schema.default === true" @update:model-value="model = $event" />
    <UInputNumber
      v-else-if="schema['x-type'] === 'number'"
      :id="id"
      v-model="number"
      :min="schema.minimum"
      :max="schema.maximum"
      :step="schema.type === 'integer' ? 1 : 0.1"
      :placeholder="placeholder"
      class="w-full"
    />
    <UTextarea v-else-if="schema['x-multiline']" :id="id" v-model="text" :maxlength="schema.maxLength" :placeholder="placeholder" autoresize class="w-full" />
    <UInput v-else :id="id" v-model="text" :maxlength="schema.maxLength" :placeholder="placeholder" class="w-full" :class="{ 'font-mono': /^https?:/.test(text ?? '') }" />
  </UFormField>
</template>
