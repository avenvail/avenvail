<template>
	<AutomationsNodeQuickPicker v-if="anchor" v-model:open="quickOpen" :context="context" :anchor="anchor" @pick="pick" @browse="browse" />
	<AutomationsNodeBrowser v-model:open="browseOpen" :context="context" :initial-query="browseQuery" @pick="pick" />
</template>

<script setup lang="ts">
const props = defineProps<{ kind: 'step' | 'trigger', workflowKind: string, anchor?: { x: number, y: number } | null, sourceOutputs?: NodeOutput[], sourceNode?: NodeItem, sourcePort?: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const me = useState<Me | null>('me')
const recent = useRecentNodes()
const context = computed<PickerContext>(() => ({
	kind: props.kind,
	workflowKind: props.workflowKind,
	isAdmin: me.value?.role === 'admin',
	sourceOutputs: props.sourceOutputs ?? [],
	sourceNode: props.sourceNode?.id,
	sourcePort: props.sourcePort,
}))

const mode = ref<'quick' | 'browse'>('browse')
const browseQuery = ref('')
let picking = false

watch(open, (value) => {
	if (!value) return
	picking = false
	mode.value = props.anchor ? 'quick' : 'browse'
	browseQuery.value = ''
}, { immediate: true })

const quickOpen = computed({
	get: () => open.value && mode.value === 'quick',
	set: (v) => { if (!v && mode.value === 'quick') open.value = false },
})
const browseOpen = computed({
	get: () => open.value && mode.value === 'browse',
	set: (v) => { if (!v && mode.value === 'browse') open.value = false },
})

function browse(query: string) {
	browseQuery.value = query
	mode.value = 'browse'
}

function pick(node: NodeItem) {
	if (picking) return
	picking = true
	emit('pick', node)
	recent.use(node.id)
	open.value = false
}
</script>
