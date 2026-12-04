<template>
	<div class="grid grid-cols-1 gap-4 lg:grid-cols-12 lg:gap-8">
		<div
			role="tablist"
			aria-label="Workflow examples"
			class="grid min-w-0 grid-cols-2 gap-2 lg:col-span-3 lg:flex lg:flex-col lg:gap-1.5"
			@keydown="onKeydown"
		>
			<button
				v-for="(example, index) in examples"
				:id="`example-tab-${example.id}`"
				:key="example.id"
				ref="tabs"
				type="button"
				role="tab"
				:aria-selected="index === active"
				:aria-controls="`example-panel-${example.id}`"
				:tabindex="index === active ? 0 : -1"
				class="group relative flex items-center gap-3 overflow-hidden rounded-lg border px-3.5 py-3 text-start transition-colors focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary sm:px-4"
				:class="index === active ? 'border-(--ui-border-accented) bg-elevated' : 'border-default hover:border-(--ui-border-accented) hover:bg-elevated/50 lg:border-transparent'"
				@click="active = index"
			>
				<span v-if="index === active" class="absolute inset-y-0 left-0 w-[3px] bg-primary" aria-hidden="true" />
				<span class="hidden font-mono text-xs sm:inline" :class="index === active ? 'text-primary' : 'text-dimmed'">{{ String(index + 1).padStart(2, '0') }}</span>
				<span class="min-w-0 text-[0.9375rem] font-medium" :class="index === active ? 'text-highlighted' : 'text-toned group-hover:text-highlighted'">{{ example.label }}</span>
				<span v-if="example.ai" class="ms-auto rounded border border-(--ui-border-accented) px-1.5 font-mono text-[0.6875rem] leading-5 text-toned">AI</span>
			</button>
		</div>

		<div class="grid min-w-0 grid-cols-1 lg:col-span-9">
			<div
				v-for="(example, index) in examples"
				:id="`example-panel-${example.id}`"
				:key="example.id"
				role="tabpanel"
				:aria-labelledby="`example-tab-${example.id}`"
				:aria-hidden="index !== active"
				class="grid min-w-0 grid-cols-1 overflow-hidden rounded-xl border border-(--ui-border-accented) bg-default [grid-area:1/1] lg:grid-cols-[1.2fr_1fr]"
				:class="index === active ? '' : 'invisible'"
			>
				<div class="min-w-0 p-5 sm:p-7">
					<p class="text-xs font-medium tracking-wide text-muted uppercase">
						Input
					</p>
					<div class="mt-3 flex items-center gap-3 rounded-lg border border-dashed border-(--ui-border-accented) px-4 py-3">
						<UIcon :name="example.incoming.icon" class="size-5 shrink-0 text-toned" />
						<div class="min-w-0">
							<p class="truncate font-mono text-sm text-highlighted">
								{{ example.incoming.name }}
							</p>
							<p class="text-sm text-muted">
								{{ example.incoming.detail }}
							</p>
						</div>
					</div>

					<p class="mt-7 text-xs font-medium tracking-wide text-muted uppercase">
						Steps
					</p>
					<ol class="mt-1">
						<li v-for="(step, i) in example.steps" :key="step.name + i" class="relative flex gap-4 pt-3">
							<span v-if="i > 0" class="absolute top-0 left-[1.1875rem] h-3 w-px bg-(--ui-border-accented)" aria-hidden="true" />
							<span v-if="i < example.steps.length - 1" class="absolute top-[3.25rem] bottom-0 left-[1.1875rem] w-px bg-(--ui-border-accented)" aria-hidden="true" />
							<span class="grid size-10 shrink-0 place-items-center rounded-lg border border-(--ui-border-accented) bg-elevated">
								<UIcon :name="step.icon" class="size-[1.125rem] text-highlighted" />
							</span>
							<div class="min-w-0 pt-0.5">
								<p class="font-medium text-highlighted">
									{{ step.name }}
								</p>
								<p class="text-sm text-toned">
									{{ step.detail }}
								</p>
							</div>
						</li>
					</ol>
				</div>

				<div class="flex flex-col gap-5 border-t border-default bg-muted p-5 sm:p-7 lg:border-t-0 lg:border-s">
					<p class="text-xs font-medium tracking-wide text-muted uppercase">
						Result
					</p>
					<dl class="divide-y divide-(--ui-border) overflow-hidden rounded-lg border border-(--ui-border-accented) bg-default">
						<div v-for="row in example.result" :key="row.label" class="grid gap-0.5 px-4 py-3">
							<dt class="text-sm text-muted">
								{{ row.label }}
							</dt>
							<dd class="font-medium break-words text-highlighted">
								{{ row.value }}
							</dd>
						</div>
					</dl>
					<p class="leading-relaxed text-toned">
						{{ example.summary }}
					</p>
					<p class="flex items-start gap-2 text-sm text-toned">
						<UIcon :name="example.ai ? 'i-lucide-plug' : 'i-lucide-check'" class="mt-0.5 size-4 shrink-0" />
						<span>{{ example.ai || 'No AI connection needed.' }}</span>
					</p>
					<a :href="example.docs" :tabindex="index === active ? 0 : -1" class="mt-auto inline-flex items-center gap-1 text-sm font-medium text-primary hover:underline">
						Build it with the guide <UIcon name="i-lucide-arrow-right" class="size-4" />
					</a>
				</div>
			</div>
		</div>
	</div>
</template>

<script setup lang="ts">
import { examples } from '~/utils/examples'

const active = ref(0)
const tabs = useTemplateRef<HTMLButtonElement[]>('tabs')

function onKeydown(event: KeyboardEvent) {
	const keys: Record<string, number> = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }
	let next: number | null = null
	if (event.key in keys) next = (active.value + keys[event.key]! + examples.length) % examples.length
	else if (event.key === 'Home') next = 0
	else if (event.key === 'End') next = examples.length - 1
	if (next === null) return
	event.preventDefault()
	active.value = next
	tabs.value?.[next]?.focus()
}
</script>
