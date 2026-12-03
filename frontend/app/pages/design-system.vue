<template>
	<UDashboardPanel id="design-system">
		<template #header>
			<UDashboardNavbar :title="t('designSystem.title')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #right>
					<UFieldGroup>
						<UButton
							v-for="m in modes" :key="m.value" :icon="m.icon" color="neutral" size="sm"
							:variant="colorMode.preference === m.value ? 'soft' : 'ghost'"
							:aria-pressed="colorMode.preference === m.value"
							@click="colorMode.preference = m.value"
						>
							{{ t(`userMenu.theme.${m.value}`) }}
						</UButton>
					</UFieldGroup>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<div class="max-w-5xl space-y-10">
				<p class="text-muted max-w-2xl">
					{{ t('designSystem.intro') }}
				</p>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.colors')" :description="t('designSystem.colorsHelp')" />
					<div class="grid gap-2 grid-cols-[repeat(auto-fill,minmax(9rem,1fr))]">
						<div v-for="c in colors" :key="c" class="rounded-lg border border-default overflow-hidden">
							<div class="h-12" :class="`bg-${c === 'neutral' ? 'inverted' : c}`" />
							<div class="px-3 py-2">
								<code class="text-code">{{ c }}</code>
							</div>
						</div>
					</div>
					<div>
						<h3 class="text-subsection text-highlighted mb-2">
							<code>iris</code>
						</h3>
						<div class="grid grid-cols-11 rounded-lg overflow-hidden border border-default">
							<div v-for="s in shades" :key="s" class="h-14 flex items-end p-1" :style="{ background: `var(--color-iris-${s})` }">
								<span class="text-[10px] font-mono" :class="s < 500 ? 'text-zinc-900' : 'text-white'">{{ s }}</span>
							</div>
						</div>
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.surfaces')" />
					<div class="grid gap-4 md:grid-cols-3">
						<ul class="space-y-2">
							<li v-for="s in surfaces" :key="s" class="rounded-md border border-default px-3 py-2" :class="[s, s === 'bg-inverted' && 'text-inverted']">
								<code class="text-code">{{ s }}</code>
							</li>
						</ul>
						<ul class="space-y-2">
							<li v-for="s in texts" :key="s" class="px-3 py-2" :class="s">
								<code class="text-code">{{ s }}</code>
							</li>
						</ul>
						<ul class="space-y-2">
							<li v-for="s in borders" :key="s" class="rounded-md border-2 px-3 py-2" :class="s">
								<code class="text-code">{{ s }}</code>
							</li>
						</ul>
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.typography')" />
					<dl class="grid grid-cols-[8rem_1fr] gap-x-6 gap-y-3 items-baseline">
						<template v-for="r in type" :key="r.role">
							<dt><code class="text-code text-muted">text-{{ r.role }}</code></dt>
							<dd :class="r.cls">
								{{ t('designSystem.sample') }}
							</dd>
						</template>
					</dl>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.buttons')" />
					<div class="overflow-x-auto">
						<table class="text-start">
							<tbody>
								<tr v-for="c in colors" :key="c">
									<th class="pe-4 py-1.5 text-start font-normal">
										<code class="text-code text-muted">{{ c }}</code>
									</th>
									<td v-for="v in buttonVariants" :key="v" class="pe-2 py-1.5">
										<UButton :color="c" :variant="v">
											{{ v }}
										</UButton>
									</td>
								</tr>
							</tbody>
						</table>
					</div>
					<div class="flex flex-wrap items-center gap-2">
						<UButton v-for="s in sizes" :key="s" :size="s" icon="i-lucide-upload">
							{{ s }}
						</UButton>
						<UButton disabled>
							{{ t('designSystem.disabled') }}
						</UButton>
						<UButton loading>
							{{ t('designSystem.loading') }}
						</UButton>
						<UButton icon="i-lucide-copy" color="neutral" variant="ghost" :aria-label="t('fileDetail.copyLink')" />
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.forms')" />
					<div class="grid gap-4 sm:grid-cols-2 max-w-3xl">
						<UFormField :label="t('tokens.name')" :description="t('designSystem.description')" :help="t('tokens.nameHelp')">
							<UInput v-model="text" :placeholder="t('designSystem.placeholder')" class="w-full" />
						</UFormField>
						<UFormField :label="t('designSystem.invalidLabel')" :error="t('designSystem.invalidError')">
							<UInput v-model="invalid" class="w-full" />
						</UFormField>
						<UFormField :label="t('sharex.linkExpiryLabel')">
							<USelect v-model="select" :items="selectItems" class="w-full" />
						</UFormField>
						<UFormField :label="t('designSystem.disabled')">
							<UInput :model-value="t('designSystem.placeholder')" disabled class="w-full" />
						</UFormField>
						<UFormField :label="t('designSystem.notes')" class="sm:col-span-2">
							<UTextarea :placeholder="t('designSystem.placeholder')" class="w-full" />
						</UFormField>
						<div class="space-y-3">
							<UCheckbox v-model="checked" :label="t('designSystem.checkbox')" />
							<USwitch v-model="enabled" :label="t('designSystem.switch')" />
						</div>
						<URadioGroup v-model="radio" :items="radioItems" />
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.status')" :description="t('designSystem.statusHelp')" />
					<div class="space-y-3">
						<div class="flex flex-wrap gap-2">
							<UBadge v-for="s in linkStates" :key="`l-${s}`" variant="subtle" :color="linkStatus[s].color" :icon="linkStatus[s].icon">
								{{ t(`common.status.${s}`) }}
							</UBadge>
							<UBadge v-for="a in (['private', 'shared'] as const)" :key="a" variant="subtle" :color="accessStatus[a].color" :icon="accessStatus[a].icon">
								{{ t(`files.${a}`) }}
							</UBadge>
							<UBadge variant="subtle" :color="tokenStatus.active.color" :icon="tokenStatus.active.icon">
								{{ t('common.status.active') }}
							</UBadge>
						</div>
						<ul class="space-y-2 max-w-md">
							<li v-for="s in uploadStates" :key="s" class="flex items-center gap-3">
								<UIcon :name="uploadStatus[s].icon" class="size-4 shrink-0" :class="statusText[uploadStatus[s].color]" />
								<span class="w-28 shrink-0">{{ t(`uploads.status.${s}`) }}</span>
								<UProgress v-if="s === 'uploading'" :model-value="42" class="flex-1" />
							</li>
						</ul>
						<div class="flex flex-wrap gap-2">
							<template v-for="c in colors" :key="c">
								<UBadge v-for="v in badgeVariants" :key="`${c}-${v}`" :color="c" :variant="v" size="sm">
									{{ c }}
								</UBadge>
							</template>
						</div>
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.feedback')" />
					<div class="grid gap-3 md:grid-cols-2">
						<UAlert v-for="c in colors" :key="c" :color="c" variant="subtle" icon="i-lucide-info" :title="c" :description="t('designSystem.alertBody')" />
					</div>
					<div class="flex flex-wrap gap-2">
						<UButton color="neutral" variant="outline" @click="toast.add({ title: t('fileDetail.linkCopied'), color: 'success', icon: 'i-lucide-link' })">
							{{ t('designSystem.showToast') }}
						</UButton>
					</div>
					<div class="space-y-2 max-w-md">
						<USkeleton class="h-4 w-2/3" />
						<USkeleton class="h-4 w-1/2" />
						<UProgress />
					</div>
				</section>

				<section class="space-y-4">
					<AppSectionHeader :title="t('designSystem.files')" />
					<ul class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,minmax(180px,1fr))]">
						<li v-for="f in sampleFiles" :key="f.name">
							<div class="rounded-lg border border-default overflow-hidden bg-default">
								<div class="aspect-[4/3] bg-elevated grid place-items-center">
									<UIcon :name="f.icon" class="size-10 text-dimmed" />
								</div>
								<div class="px-3 py-2 flex items-center gap-2 border-t border-default">
									<div class="min-w-0 flex-1">
										<p class="truncate" :title="f.name">
											{{ f.name }}
										</p>
										<p class="text-meta text-muted tabular-nums">
											{{ formatBytes(f.size) }}
										</p>
									</div>
									<UIcon :name="accessStatus[f.access].icon" class="size-4 shrink-0 text-muted" />
								</div>
							</div>
						</li>
					</ul>
					<div class="grid gap-3 md:grid-cols-2">
						<UEmpty icon="i-lucide-files" :title="t('files.emptyTitle')" :description="t('files.emptyDescription')" :actions="[{ label: t('files.chooseFiles'), icon: 'i-lucide-upload' }]" />
						<UEmpty icon="i-lucide-search-x" :title="t('files.noMatches')" :actions="[{ label: t('files.clearFilters'), color: 'neutral', variant: 'outline' }]" />
					</div>
					<UCard class="max-w-md">
						<template #header>
							<h3 class="text-subsection text-highlighted">
								{{ t('designSystem.card') }}
							</h3>
						</template>
						<p class="text-muted">
							{{ t('designSystem.alertBody') }}
						</p>
					</UCard>
				</section>
			</div>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { BadgeProps, ButtonProps } from '@nuxt/ui'

const { t } = useI18n()
const colorMode = useColorMode()

const colors = ['primary', 'secondary', 'success', 'info', 'warning', 'error', 'neutral'] as const
const buttonVariants = ['solid', 'outline', 'soft', 'subtle', 'ghost', 'link'] as const satisfies ButtonProps['variant'][]
const badgeVariants = ['solid', 'outline', 'soft', 'subtle'] as const satisfies BadgeProps['variant'][]
const sizes = ['xs', 'sm', 'md', 'lg', 'xl'] as const
const shades = [50, 100, 200, 300, 400, 500, 600, 700, 800, 900, 950] as const

const surfaces = ['bg-default', 'bg-muted', 'bg-elevated', 'bg-accented', 'bg-inverted']
const texts = ['text-highlighted', 'text-default', 'text-toned', 'text-muted', 'text-dimmed']
const borders = ['border-default', 'border-muted', 'border-accented', 'border-control']

const type = [
	{ role: 'title', cls: 'text-title text-highlighted' },
	{ role: 'section', cls: 'text-section text-highlighted' },
	{ role: 'subsection', cls: 'text-subsection text-highlighted' },
	{ role: 'body', cls: 'text-body' },
	{ role: 'meta', cls: 'text-meta text-muted' },
	{ role: 'code', cls: 'text-code font-mono' },
] as const

const modes = [
	{ value: 'light', icon: 'i-lucide-sun' },
	{ value: 'dark', icon: 'i-lucide-moon' },
	{ value: 'system', icon: 'i-lucide-monitor' },
] as const

const text = ref('')
const invalid = ref('not a url')
const select = ref('7')
const selectItems = computed(() => [1, 7, 30].map(d => ({ label: t('designSystem.days', d), value: String(d) })))
const checked = ref(true)
const enabled = ref(true)
const radio = ref('private')
const radioItems = computed(() => [
	{ label: t('files.private'), value: 'private' },
	{ label: t('files.shared'), value: 'shared' },
])

const longName = 'screenshot-2026-11-28-at-18.42.07-quarterly-infrastructure-review-final-v3.png'
const sampleFiles = computed(() => [
	{ name: 'screenshot.png', size: 186_368, icon: 'i-lucide-file-image', access: 'private' as const },
	{ name: longName, size: 4_194_304, icon: 'i-lucide-file-image', access: 'shared' as const },
	{ name: 'recording.mp4', size: 25_165_824, icon: 'i-lucide-file-video', access: 'shared' as const },
	{ name: 'error-log.txt', size: 4_096, icon: 'i-lucide-file-text', access: 'private' as const },
])

const linkStates = Object.keys(linkStatus) as LinkState[]
const uploadStates = Object.keys(uploadStatus) as UploadStatus[]

const toast = useToast()
</script>
