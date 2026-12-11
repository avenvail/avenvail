<template>
	<section class="space-y-2" :aria-labelledby="headingId" :data-testid="testid">
		<h4 :id="headingId" class="text-sm font-semibold text-highlighted">
			{{ title }}
		</h4>
		<p v-if="notice" class="flex items-start gap-1.5 text-sm text-muted" data-testid="branches-notice">
			<UIcon name="i-lucide-info" class="size-4 shrink-0 mt-0.5" />
			{{ notice }}
		</p>
		<dl v-else class="grid grid-cols-[minmax(0,max-content)_minmax(0,1fr)] gap-x-4 gap-y-1.5 text-sm">
			<template v-for="branch in branches" :key="branch.key ?? branch.port">
				<dt class="flex items-start gap-2 min-w-0" :data-testid="`branch-${branch.key ?? branch.port}`" :data-invalid="branch.invalid || undefined">
					<UIcon :name="branch.icon ?? 'i-lucide-corner-down-right'" class="size-4 shrink-0 mt-0.5" :class="branch.invalid ? 'text-warning' : 'text-muted'" />
					<span class="font-medium text-highlighted truncate">{{ branchName(branch) }}</span>
				</dt>
				<dd :class="branch.invalid ? 'text-warning' : 'text-muted'" :data-testid="`branch-text-${branch.key ?? branch.port}`">
					{{ branch.text }}
				</dd>
			</template>
		</dl>
	</section>
</template>

<script setup lang="ts">
export interface BranchLine {
	port: string
	text: string
	key?: string
	icon?: string
	invalid?: boolean
	/** The name to show instead of the port's own, such as "True branch". */
	label?: string
}

defineProps<{ title: string, branches: BranchLine[], notice?: string, testid?: string }>()
const { t } = useI18n()
const headingId = useId()

function branchName(branch: BranchLine) {
	return branch.label ?? (branch.port ? portName(t, branch.port) : '')
}
</script>
