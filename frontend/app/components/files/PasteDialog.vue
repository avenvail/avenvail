<template>
	<UModal v-model:open="open" :title="t('pastes.title')" :description="t('pastes.description')" :ui="{ content: 'sm:max-w-3xl' }">
		<template #body>
			<form id="paste-form" class="flex flex-col gap-4" data-testid="paste-form" @submit.prevent="submit">
				<div class="grid gap-4 sm:grid-cols-[1fr_14rem]">
					<UFormField :label="t('pastes.name')" :hint="t('pastes.optional')">
						<UInput v-model="name" :placeholder="placeholder" maxlength="255" class="w-full" data-testid="paste-name" />
					</UFormField>
					<UFormField :label="t('pastes.language')">
						<USelectMenu v-model="language" :items="languageItems" value-key="value" class="w-full" data-testid="paste-language" />
					</UFormField>
				</div>
				<UFormField :label="t('pastes.content')">
					<UTextarea
						v-model="text" autofocus :rows="16" :maxrows="24" autoresize
						class="w-full" :ui="{ base: 'font-mono text-code [font-variant-ligatures:none] [tab-size:4]' }"
						spellcheck="false" autocapitalize="off" autocomplete="off" data-testid="paste-content"
					/>
				</UFormField>
			</form>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.cancel') }}
				</UButton>
				<UButton type="submit" form="paste-form" :disabled="!text" data-testid="paste-save">
					{{ t('pastes.save') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
const props = defineProps<{ initialText?: string }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ create: [file: File] }>()

const { t } = useI18n()
const name = ref('')
const text = ref('')
const language = ref('text')

const languageItems = computed(() => pasteLanguages.map(l => ({ value: l.value, label: l.label ?? t('pastes.plainText') })))
const selected = computed(() => pasteLanguages.find(l => l.value === language.value) ?? pasteLanguages[0]!)
const placeholder = computed(() => `paste${selected.value.extension}`)

watch(open, (v) => {
	if (!v) return
	name.value = ''
	text.value = props.initialText ?? ''
	language.value = 'text'
}, { immediate: true })

watch(name, (value) => {
	const typed = pasteLanguageOf(value)
	if (typed) language.value = typed.value
})

function submit() {
	if (!text.value) return
	emit('create', pasteFile(text.value, name.value, selected.value))
	open.value = false
}
</script>
