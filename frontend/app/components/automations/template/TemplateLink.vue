<script setup lang="ts">
import type { Editor } from '@tiptap/core'

const props = defineProps<{ editor: Editor, choices: ValueChoice[], sourceLabel: (source: string) => string, tokens: boolean, size?: 'xs' | 'sm' }>()
const { t } = useI18n()

const open = ref(false)
const picking = ref(false)
const href = ref('')
const active = computed(() => props.editor.isActive('link'))
const error = computed(() => href.value.trim() && !safeHref(href.value.trim()) ? t('automations.template.linkUnsafe') : '')

watch(open, (value) => {
  if (!value) return
  picking.value = false
  href.value = String(props.editor.getAttributes('link').href ?? '')
})

function apply() {
  const value = href.value.trim()
  if (!value) return remove()
  if (!safeHref(value)) return
  const chain = props.editor.chain().focus().extendMarkRange('link')
  if (props.editor.state.selection.empty && !active.value) chain.insertContent({ type: 'text', text: value, marks: [{ type: 'link', attrs: { href: value } }] }).run()
  else chain.setLink({ href: value }).run()
  open.value = false
}

function remove() {
  props.editor.chain().focus().extendMarkRange('link').unsetLink().run()
  open.value = false
}

function pick(path: string) {
  href.value = expressionFor(path)
  picking.value = false
}

function isolate(e: KeyboardEvent) {
  if (e.key !== 'Escape') e.stopPropagation()
}
</script>

<template>
  <UPopover v-model:open="open" :content="{ align: 'start', side: 'bottom' }">
    <UTooltip :text="t('automations.template.format.link')">
      <UButton
        icon="i-lucide-link"
        :size="size ?? 'xs'"
        color="neutral"
        :variant="active ? 'soft' : 'ghost'"
        :active="active"
        :aria-label="t('automations.template.format.link')"
        :aria-pressed="active"
        data-testid="format-link"
        @mousedown.prevent
      />
    </UTooltip>
    <template #content>
      <div class="w-80 max-w-[calc(100vw-2rem)]" data-testid="link-popover" @keydown="isolate">
        <AutomationsValueTree v-if="picking" :choices="choices" want="any" :source-label="sourceLabel" @pick="pick" />
        <form v-else class="p-3 space-y-2" @submit.prevent="apply">
          <UFormField :label="t('automations.template.linkAddress')" :error="error || undefined" size="sm">
            <UInput v-model="href" placeholder="https://" size="sm" class="w-full" autofocus data-testid="link-href" />
          </UFormField>
          <div class="flex items-center gap-1">
            <UButton v-if="tokens" size="xs" color="neutral" variant="ghost" icon="i-lucide-braces" :label="t('automations.template.linkValue')" data-testid="link-value" @click="picking = true" />
            <span class="flex-1" />
            <UButton v-if="active" size="xs" color="neutral" variant="ghost" :label="t('automations.template.linkRemove')" data-testid="link-remove" @click="remove" />
            <UButton type="submit" size="xs" :label="t('automations.template.linkApply')" :disabled="!!error" data-testid="link-apply" />
          </div>
        </form>
      </div>
    </template>
  </UPopover>
</template>
