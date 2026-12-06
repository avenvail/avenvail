<template>
	<UModal v-model:open="open" :title="t('pastes.title')" :description="t('pastes.description')" :ui="{ content: 'sm:max-w-3xl' }">
		<template #body>
			<form id="paste-form" class="flex flex-col gap-4" data-testid="paste-form" @submit.prevent="submit">
				<div class="grid gap-4 sm:grid-cols-[1fr_14rem]">
					<UFormField :label="t('pastes.name')" :hint="t('pastes.optional')">
						<UInput v-model="name" :placeholder="placeholder" maxlength="255" class="w-full" data-testid="paste-name" />
					</UFormField>
					<UFormField :label="t('pastes.language')" :hint="detected ? t('pastes.detected') : undefined">
						<USelectMenu v-model="language" :items="languageItems" value-key="value" class="w-full" data-testid="paste-language" @update:model-value="choose" />
					</UFormField>
				</div>
				<UFormField :label="t('pastes.content')">
					<LazyCodeEditor v-model="text" :language="language" :label="t('pastes.content')" :placeholder="t('pastes.placeholder')" autofocus />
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
const chosen = ref(false)
const detected = computed(() => !chosen.value && language.value !== 'text')

const languageItems = computed(() => pasteLanguages.map(l => ({ value: l.value, label: l.label ?? t('pastes.plainText') })))
const selected = computed(() => pasteLanguages.find(l => l.value === language.value) ?? pasteLanguages[0]!)
const placeholder = computed(() => `paste${selected.value.extension}`)

watch(open, (v) => {
	if (!v) return
	name.value = ''
	text.value = props.initialText ?? ''
	chosen.value = false
	language.value = detectPasteLanguage(text.value) ?? 'text'
}, { immediate: true })

watch(name, (value) => {
	const typed = pasteLanguageOf(value)
	if (!typed) return
	language.value = typed.value
	chosen.value = true
})

let detecting: ReturnType<typeof setTimeout> | undefined
watch(text, (value) => {
	clearTimeout(detecting)
	if (chosen.value) return
	detecting = setTimeout(() => {
		if (!chosen.value) language.value = detectPasteLanguage(value) ?? 'text'
	}, 300)
})
onBeforeUnmount(() => clearTimeout(detecting))

function choose(value: string) {
	chosen.value = true
	const named = pasteLanguageOf(name.value)
	const picked = pasteLanguages.find(l => l.value === value)
	if (named && picked && named.value !== picked.value) name.value = pasteFileName(name.value, picked)
}

function submit() {
	if (!text.value) return
	clearTimeout(detecting)
	if (!chosen.value) language.value = detectPasteLanguage(text.value) ?? 'text'
	emit('create', pasteFile(text.value, name.value, selected.value))
	open.value = false
}
</script>
