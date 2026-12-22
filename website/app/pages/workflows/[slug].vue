<template>
	<main v-if="page" id="content" class="px-4 pt-10 pb-20 sm:px-6 sm:pt-12 lg:pt-14">
		<article class="mx-auto max-w-(--site-wide)">
			<nav aria-label="Breadcrumb" class="text-sm text-muted">
				<NuxtLink to="/workflows" class="hover:text-highlighted">
					Workflow templates
				</NuxtLink>
				<span aria-hidden="true" class="mx-2 text-dimmed">/</span>
				<span aria-current="page">{{ page.name }}</span>
			</nav>

			<header class="mt-6 grid gap-8 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-8">
					<p v-if="!page.published" class="mb-4 inline-flex rounded-md border border-(--ui-border-accented) px-2 py-0.5 text-xs font-medium text-highlighted">
						Draft: not published until it has a verified example
					</p>
					<div class="flex items-center gap-3">
						<span class="flex size-10 shrink-0 items-center justify-center rounded-lg bg-primary/10 text-primary">
							<UIcon :name="`i-lucide-${page.icon}`" class="size-5" />
						</span>
						<p class="font-medium text-muted">
							{{ categories[page.category] }}
						</p>
					</div>
					<h1 class="mt-5 text-4xl leading-[1.05] font-semibold tracking-[-0.035em] text-balance text-highlighted sm:text-5xl">
						{{ page.title }}
					</h1>
					<WorkflowsRichBlocks :blocks="page.intro.slice(0, 1)" class="mt-5 max-w-3xl text-xl leading-relaxed text-highlighted" />
					<WorkflowsRichBlocks v-if="page.intro.length > 1" :blocks="page.intro.slice(1)" class="mt-3 max-w-3xl leading-relaxed text-toned" />
					<WorkflowsBadges :page="page" class="mt-6" />
				</div>
				<WorkflowsActions :slug="page.slug" class="lg:col-span-4 lg:flex-col lg:items-stretch lg:self-end" />
			</header>

			<section v-if="page.example" aria-labelledby="example" class="mt-12 border-t border-(--ui-border-accented) pt-6">
				<div class="flex flex-col gap-2 sm:flex-row sm:items-baseline sm:justify-between">
					<h2 id="example" class="text-2xl font-semibold tracking-tight text-highlighted">
						Example
					</h2>
					<p v-if="page.example.match" class="inline-flex items-center gap-1.5 text-toned">
						<UIcon name="i-lucide-badge-check" class="size-4 text-primary" />
						{{ page.example.match === 'v1' ? 'Recorded with workflow version 1' : 'Verified on Avenvail' }} · {{ formatDate(page.example.date) }}
					</p>
					<p v-else class="inline-flex items-center gap-1.5 text-warning">
						<UIcon name="i-lucide-triangle-alert" class="size-4" />
						Out of date: the template or example changed since this run
					</p>
				</div>

				<div class="mt-6 grid items-start gap-6 lg:grid-cols-[minmax(0,32rem)_auto_fit-content(32rem)] lg:justify-center lg:gap-10">
					<figure class="min-w-0">
						<figcaption class="mb-3">
							<span class="text-sm font-semibold tracking-wide text-primary uppercase">Before</span>
							<span class="mt-1 block text-toned">
								{{ page.example.input.paste ? 'Saved as a paste:' : 'Uploaded as' }} <span class="font-mono text-[0.9375rem] text-highlighted">{{ page.example.input.name }}</span><template v-if="startedBy">, {{ startedBy }}</template>
							</span>
						</figcaption>
						<img
							v-if="page.example.input.type.startsWith('image/')"
							:src="`/workflows/${page.slug}/${page.example.input.file}`"
							:width="inputSize?.width"
							:height="inputSize?.height"
							:alt="`The uploaded file, ${page.example.input.name}.`"
							decoding="async"
							class="block h-auto w-full rounded-xl border border-default"
						>
						<template v-else-if="page.example.poster">
							<img
								:src="`/workflows/${page.slug}/${page.example.poster}`"
								:width="page.example.sizes[page.example.poster]?.width"
								:height="page.example.sizes[page.example.poster]?.height"
								:alt="`The first frame of ${page.example.input.name}.`"
								decoding="async"
								class="block h-auto max-h-[32rem] w-auto max-w-full rounded-xl border border-default bg-black"
							>
							<p class="mt-2 text-sm text-muted">
								Not every browser plays this kind of video, so this is its first frame.
								<a :href="`/workflows/${page.slug}/${page.example.input.file}`" :download="page.example.input.name" class="font-medium text-primary hover:underline">Download the video</a>
							</p>
						</template>
						<video
							v-else-if="page.example.input.type.startsWith('video/')"
							:src="`/workflows/${page.slug}/${page.example.input.file}`"
							controls
							preload="metadata"
							class="block h-auto w-full rounded-xl border border-default bg-black"
						/>
						<audio
							v-else-if="page.example.input.type.startsWith('audio/')"
							:src="`/workflows/${page.slug}/${page.example.input.file}`"
							controls
							preload="metadata"
							class="block w-full"
						/>
						<pre v-else-if="page.example.inputText" class="overflow-x-auto rounded-xl border border-default bg-elevated/50 p-4 font-mono text-sm leading-relaxed text-highlighted">{{ page.example.inputText }}</pre>
						<a v-else :href="`/workflows/${page.slug}/${page.example.input.file}`" class="inline-flex items-center gap-2 font-medium text-primary hover:underline">
							<UIcon name="i-lucide-file" class="size-4" />
							Open the input file
						</a>
					</figure>
					<UIcon name="i-lucide-arrow-right" class="hidden size-6 text-dimmed lg:mt-44 lg:block" />
					<figure class="min-w-0">
						<figcaption class="mb-3">
							<span class="text-sm font-semibold tracking-wide text-primary uppercase">After</span>
							<span class="mt-1 block text-toned">{{ onlyMessages ? (page.example.output.messages?.some(m => m.attachment) ? 'What it posted: the file, with its name as the caption.' : 'The message it sent, word for word.') : page.example.output.quarantined ? 'The upload on the Quarantine page.' : page.example.shown ? `What it saved, ${page.example.shown}, in Avenvail.` : 'The same file in Avenvail.' }}</span>
						</figcaption>
						<ShotFrame v-if="!onlyMessages" class="w-fit max-w-full bg-default">
							<WorkflowsThemedImage
								:slug="page.slug"
								:file="page.example.screenshot"
								:sizes="page.example.sizes"
								:alt="`${page.example.shown ?? page.example.input.name} in Avenvail after the workflow ran.`"
								:scale="0.6"
							/>
						</ShotFrame>
						<div v-for="(message, i) in page.example.output.messages ?? []" :key="i" class="rounded-xl border border-default bg-elevated/50 p-5" :class="{ 'mt-4': !onlyMessages }">
							<p class="flex items-center gap-2 text-sm text-muted">
								<UIcon :name="message.attachment ? 'i-lucide-send' : 'i-lucide-bell'" class="size-4" />
								{{ message.attachment ? 'Posted to' : 'Sent to' }} {{ message.to }}
							</p>
							<template v-if="message.attachment">
								<img
									v-if="page.example.input.type.startsWith('image/')"
									:src="`/workflows/${page.slug}/${page.example.input.file}`"
									:width="inputSize?.width"
									:height="inputSize?.height"
									:alt="`${message.attachment}, attached to the message.`"
									decoding="async"
									class="mt-3 block h-auto max-h-72 w-auto max-w-full rounded-lg border border-default"
								>
								<p v-else class="mt-3 inline-flex items-center gap-2 rounded-lg border border-default bg-default px-3 py-2 font-mono text-sm text-highlighted">
									<UIcon name="i-lucide-file" class="size-4 text-muted" />
									{{ message.attachment }}
								</p>
							</template>
							<p class="mt-3 font-semibold text-highlighted">
								{{ message.text.split('\n')[0] }}
							</p>
							<p class="mt-1 leading-relaxed whitespace-pre-wrap text-toned">
								{{ message.text.split('\n').slice(1).join('\n') }}
							</p>
							<p v-if="message.link" class="mt-3 flex min-w-0 items-center gap-2 text-sm text-muted">
								<UIcon name="i-lucide-link" class="size-4 shrink-0" />
								<span class="sr-only">Link in the message:</span>
								<span class="truncate font-mono text-toned">{{ message.link }}</span>
							</p>
						</div>
						<dl v-if="changes.length" class="mt-4 grid grid-cols-[auto_1fr] gap-x-4 gap-y-2" aria-label="What changed">
							<template v-for="change in changes" :key="`${change.label}-${change.value}`">
								<dt class="flex items-center gap-2 text-muted">
									<UIcon :name="change.icon" class="size-4" />
									{{ change.label }}
								</dt>
								<dd class="min-w-0 text-highlighted" :class="{ 'font-mono text-[0.9375rem]': change.mono }">
									<span v-if="change.chips" class="flex flex-wrap gap-1.5">
										<span v-for="chip in change.chips" :key="chip" class="rounded-md bg-elevated px-2 py-0.5 text-sm">{{ chip }}</span>
									</span>
									<template v-else>
										{{ change.value }}
									</template>
									<span v-if="change.note" class="block font-sans text-sm text-muted">{{ change.note }}</span>
								</dd>
							</template>
						</dl>
					</figure>
				</div>

				<figure v-if="page.example.search" class="mt-8">
					<figcaption class="mb-3 text-toned">
						Search the library for <span class="font-medium text-highlighted">“{{ page.example.search.query }}”</span> and it comes up.
					</figcaption>
					<ShotFrame class="w-fit max-w-full overflow-x-auto! bg-default">
						<WorkflowsThemedImage
							:slug="page.slug"
							:file="page.example.search.screenshot"
							:sizes="page.example.sizes"
							:alt="`Searching the Avenvail library for ${page.example.search.query} finds ${page.example.input.name}.`"
							wide
						/>
					</ShotFrame>
				</figure>

				<details class="group mt-6 rounded-xl border border-default">
					<summary class="flex cursor-pointer items-center justify-between gap-3 px-4 py-3 font-medium text-highlighted">
						Example details
						<UIcon name="i-lucide-chevron-down" class="size-4 text-muted transition-transform group-open:rotate-180" />
					</summary>
					<div class="grid gap-x-10 gap-y-6 border-t border-default p-4 lg:grid-cols-2">
						<div class="space-y-3 text-toned">
							<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
								<dt class="text-muted">
									Avenvail
								</dt>
								<dd class="font-mono text-sm">
									{{ page.example.avenvail }}
								</dd>
								<template v-for="item in page.example.configuration" :key="item.label">
									<dt class="text-muted">
										{{ item.label }}
									</dt>
									<dd>{{ item.value }}</dd>
								</template>
							</dl>
							<p class="text-sm leading-relaxed">
								<template v-if="page.ai !== 'none'">
									Captured from one real run with the models above, cropped for clarity. Another model, or the same one on another day, can word things differently.
								</template>
								<template v-else>
									Captured from a real run, cropped for clarity.
								</template>
							</p>
							<p v-if="inputAsset" class="text-sm leading-relaxed break-words">
								Input: {{ inputAsset.source }} By {{ inputAsset.author }}, {{ inputAsset.license }}.
							</p>
						</div>
						<dl v-if="page.example.output.attachments?.length || page.example.output.fields?.length || page.example.output.transcript || page.example.output.files?.some(f => f.text)" class="divide-y divide-default">
							<div v-if="page.example.output.transcript" class="py-2 first:pt-0">
								<dt class="text-sm text-muted">
									Transcript
								</dt>
								<dd class="mt-1.5 max-h-80 overflow-auto rounded-lg bg-elevated p-3 text-sm leading-relaxed whitespace-pre-wrap text-highlighted">
									{{ page.example.output.transcript.text }}
								</dd>
							</div>
							<div v-for="saved in (page.example.output.files ?? []).filter(f => f.text)" :key="saved.name" class="py-2 first:pt-0">
								<dt class="text-sm text-muted">
									{{ saved.name }}
								</dt>
								<dd class="mt-1.5 max-h-80 overflow-auto rounded-lg bg-elevated p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap text-highlighted">
									{{ saved.text }}
								</dd>
							</div>
							<div v-for="field in page.example.output.fields ?? []" :key="field.name" class="py-2 first:pt-0">
								<dt class="text-sm text-muted">
									{{ field.name }}
								</dt>
								<dd class="mt-0.5 text-highlighted">
									{{ field.value }}
								</dd>
							</div>
							<div v-for="attachment in page.example.output.attachments ?? []" :key="attachment.name" class="py-2 first:pt-0">
								<dt class="text-sm text-muted">
									{{ attachment.name }} attachment
								</dt>
								<dd class="mt-1.5 max-h-80 overflow-auto rounded-lg bg-elevated p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap text-highlighted">
									{{ attachment.text }}
								</dd>
							</div>
						</dl>
					</div>
				</details>
			</section>

			<section aria-labelledby="how" class="mt-12 border-t border-(--ui-border-accented) pt-6">
				<div class="flex flex-col gap-2 lg:flex-row lg:items-baseline lg:justify-between">
					<h2 id="how" class="text-2xl font-semibold tracking-tight text-highlighted">
						How it works
					</h2>
				</div>
				<WorkflowsCanvasViewer
					v-if="page.shot"
					:slug="page.slug"
					:name="page.name"
					:shot="page.shot"
					:demo-url="`${links.demo}/automations/templates/${page.slug}`"
					:alt="`The ${page.name} workflow in the Avenvail editor: ${page.overview.join(' ')}`"
					class="mt-6"
				/>
				<ol class="mt-6 grid gap-x-8 gap-y-3 sm:grid-cols-2 lg:grid-cols-3">
					<li v-for="(step, i) in page.overview" :key="i" class="flex gap-3 leading-relaxed text-toned">
						<span class="mt-1 font-mono text-xs text-primary">{{ String(i + 1).padStart(2, '0') }}</span>
						<span>{{ step }}</span>
					</li>
				</ol>
			</section>

			<section aria-labelledby="needs" class="mt-12 border-t border-(--ui-border-accented) pt-6">
				<h2 id="needs" class="text-2xl font-semibold tracking-tight text-highlighted">
					Requirements
				</h2>
				<div class="mt-6 grid gap-8 lg:gap-10" :class="optional.length ? 'lg:grid-cols-3' : 'lg:grid-cols-2'">
					<div>
						<h3 class="font-semibold text-highlighted">
							What you'll need
						</h3>
						<ul v-if="required.length || page.workers.length" class="mt-3 space-y-4">
							<li v-for="c in required" :key="c.key" class="flex gap-3">
								<UIcon :name="integrations[c.integration]?.icon ?? 'i-lucide-plug'" class="mt-1 size-5 shrink-0 text-toned" />
								<div>
									<p class="font-medium text-highlighted">
										{{ c.requirement }}
									</p>
									<p class="mt-0.5 leading-relaxed text-toned">
										{{ c.description ?? connectionHelp(c.integration) }}
										<a :href="`${links.docs}${integrations[c.integration]?.docs ?? '/connections'}`" class="font-medium text-primary hover:underline">Set one up</a>
									</p>
								</div>
							</li>
							<li v-for="w in page.workers" :key="w.label" class="flex gap-3">
								<UIcon :name="w.icon" class="mt-1 size-5 shrink-0 text-toned" />
								<div>
									<p class="font-medium text-highlighted">
										{{ w.label }}
									</p>
									<p class="mt-0.5 leading-relaxed text-toned">
										{{ w.description }}
										<a :href="`${links.docs}${w.docs}`" class="font-medium text-primary hover:underline">Set it up</a>
									</p>
								</div>
							</li>
						</ul>
						<p v-else class="mt-3 leading-relaxed text-toned">
							Nothing outside Avenvail. It runs on a plain install.
						</p>
					</div>
					<div>
						<h3 class="font-semibold text-highlighted">
							What you'll configure
						</h3>
						<ul v-if="page.settings.length || page.creates.length" class="mt-3 divide-y divide-default border-y border-default">
							<li v-for="r in page.creates" :key="r.name" class="py-2.5">
								<p class="flex items-baseline justify-between gap-4">
									<span class="text-highlighted">{{ r.name }} {{ resourceTypes[r.type] }}</span>
									<span class="text-sm text-muted">Existing or new</span>
								</p>
								<p v-if="r.description" class="text-toned">
									{{ r.description }}
								</p>
							</li>
							<li v-for="s in page.settings" :key="s.name" class="py-2.5">
								<p class="flex items-baseline justify-between gap-4">
									<span class="text-highlighted">{{ s.name }}</span>
									<span class="text-sm text-muted">{{ s.value ? `Default: ${s.value}` : 'Empty by default' }}</span>
								</p>
								<p v-if="s.description" class="text-toned">
									{{ s.description }}
								</p>
							</li>
						</ul>
						<p v-else class="mt-3 text-toned">
							Nothing. It works as it is.
						</p>
					</div>
					<div v-if="optional.length">
						<h3 class="font-semibold text-highlighted">
							Optional
						</h3>
						<ul class="mt-3 space-y-4">
							<li v-for="c in optional" :key="c.key" class="flex gap-3">
								<UIcon :name="integrations[c.integration]?.icon ?? 'i-lucide-plug'" class="mt-1 size-5 shrink-0 text-toned" />
								<div>
									<p class="font-medium text-highlighted">
										{{ c.requirement }}
									</p>
									<p class="mt-0.5 leading-relaxed text-toned">
										{{ c.description ?? connectionHelp(c.integration) }}
									</p>
								</div>
							</li>
						</ul>
					</div>
				</div>
			</section>

			<section aria-labelledby="setup" class="mt-12 grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:grid-cols-12 lg:gap-10">
				<h2 id="setup" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
					Set it up
				</h2>
				<div class="space-y-5 leading-relaxed text-toned lg:col-span-8">
					<ol class="list-decimal space-y-2 ps-5 marker:text-primary">
						<li class="ps-1">
							Open <strong class="font-semibold text-highlighted">Workflows</strong> in Avenvail.
						</li>
						<li class="ps-1">
							Select <strong class="font-semibold text-highlighted">Browse templates</strong>.
						</li>
						<li class="ps-1">
							Choose <strong class="font-semibold text-highlighted">{{ page.name }}</strong> and configure its settings.
						</li>
						<li class="ps-1">
							Select <strong class="font-semibold text-highlighted">Create workflow</strong>, then <a :href="`${links.docs}/automations/testing`" class="font-medium text-primary hover:underline">test it</a> with a file of your own, publish it and turn it on.
						</li>
					</ol>
					<WorkflowsRichBlocks v-if="page.setup.length" :blocks="page.setup" />
					<p>
						Not in your templates yet? <a :href="`/workflows/${page.slug}/template.json`" :download="`${page.slug}.json`" class="font-medium text-primary hover:underline">Download the template</a> and choose <strong class="font-semibold text-highlighted">Import</strong> on the Workflows page instead.
						<template v-if="page.guide">
							For a longer walkthrough, see <a :href="`${links.docs}${page.guide}`" class="font-medium text-primary hover:underline">the guide in the docs</a>.
						</template>
					</p>
					<p class="text-muted">
						New to Avenvail? It's a self-hosted file library with workflows, open source under the AGPL.
						<NuxtLink to="/#install" class="font-medium text-primary hover:underline">Install it</NuxtLink> or
						<a :href="links.demo" class="font-medium text-primary hover:underline">try the demo</a>.
					</p>
				</div>
			</section>

			<section aria-labelledby="yours" class="mt-12 grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:grid-cols-12 lg:gap-10">
				<h2 id="yours" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
					Make it yours
				</h2>
				<WorkflowsRichBlocks :blocks="page.makeItYours" class="leading-relaxed text-toned lg:col-span-8" />
			</section>

			<section aria-labelledby="try" class="mt-12 flex flex-col gap-5 rounded-xl border border-default bg-elevated/40 p-6 sm:flex-row sm:items-center sm:justify-between">
				<div>
					<h2 id="try" class="text-xl font-semibold tracking-tight text-highlighted">
						Try this workflow
					</h2>
					<p class="mt-1 text-toned">
						Open it in the demo with nothing to install, or download it for your own Avenvail.
					</p>
				</div>
				<WorkflowsActions :slug="page.slug" class="shrink-0" />
			</section>

			<section v-if="related.length" aria-labelledby="related" class="mt-12 border-t border-(--ui-border-accented) pt-6">
				<h2 id="related" class="text-2xl font-semibold tracking-tight text-highlighted">
					Related templates
				</h2>
				<ul class="mt-6 grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
					<li v-for="other in related" :key="other.slug" class="flex">
						<WorkflowsCard :page="other" class="w-full" />
					</li>
				</ul>
			</section>
		</article>
	</main>
</template>

<script setup lang="ts">
import pages from '#workflow-library'
import { integrations, categories } from '../../../workflows/labels'

const { links } = useAppConfig()
const route = useRoute()
const page = pages.find(p => p.slug === route.params.slug)
if (!page) throw createError({ statusCode: 404, statusMessage: 'Template not found', fatal: true })

const related = page.related.map(slug => pages.find(p => p.slug === slug)!).filter(Boolean)
const resourceTypes = { folder: 'folder', tag: 'tag', field: 'field' }
const required = page.connections.filter(c => c.required)
const optional = page.connections.filter(c => !c.required)
const example = page.example
const inputAsset = example?.assets[example.input.file]
const inputSize = example?.sizes[example.input.file]
const onlyMessages = !!example?.output.messages?.length && Object.keys(example.output).length === 1

interface Change { label: string, icon: string, value?: string, chips?: string[], mono?: boolean, note?: string }
/** What the run changed, in a few short lines under the After screenshot. */
function languageName(code: string) {
	try {
		return new Intl.DisplayNames(['en'], { type: 'language' }).of(code) ?? code
	}
	catch {
		return code
	}
}
function bytes(n: number) {
	return n < 1024 * 1024 ? `${Math.round(n / 1024)} KB` : `${(n / 1024 / 1024).toFixed(1)} MB`
}
const startedBy = example?.input.tag
	? `then tagged “${example.input.tag}”`
	: example?.input.field
		? `then ${example.input.field.split('=')[0]} set to “${example.input.field.split('=').slice(1).join('=')}”`
		: example?.input.failedIn
			? `with “${example.input.failedIn}” on, which couldn't process it`
			: example?.input.folder ? `into ${example.input.folder}` : null
const changes: Change[] = example
	? [
			...(example.output.transcript ? [{ label: 'Transcribed', icon: 'i-lucide-audio-lines', value: `Speech in ${languageName(example.output.transcript.language)}, kept with the file and searchable` }] : []),
			...(example.output.name ? [{ label: 'Renamed', icon: 'i-lucide-pencil', value: example.output.name, mono: true }] : []),
			...(example.output.folder ? [{ label: 'Moved to', icon: 'i-lucide-folder', value: example.output.folder.split('/').join(' / ') }] : []),
			...(example.output.tags?.length ? [{ label: 'Tagged', icon: 'i-lucide-tag', chips: example.output.tags }] : []),
			...(example.output.fields ?? []).map(f => ({ label: f.name, icon: 'i-lucide-text-cursor-input', value: f.value })),
			...(example.output.attachments ?? []).map(a => ({ label: a.name, icon: 'i-lucide-paperclip', value: 'Added and indexed for search' })),
			...(example.output.size ? [{ label: 'Size', icon: 'i-lucide-minimize-2', value: `${bytes(example.output.size.before)} → ${bytes(example.output.size.after)}, ${Math.round((1 - example.output.size.after / example.output.size.before) * 100)}% smaller` }] : []),
			...(example.output.sent ?? []).map(c => ({ label: `Sent to ${c.to}`, icon: 'i-lucide-cloud-upload', value: c.where, mono: c.where.includes('/') })),
			...(example.output.video ? [{ label: 'Video', icon: 'i-lucide-film', value: `${example.output.video.before} → ${example.output.video.after}` }] : []),
			...(example.output.files ?? []).map(f => ({ label: 'Saved', icon: 'i-lucide-file-plus', value: f.name, mono: true, note: [f.folder && `In ${f.folder.split('/').join(' / ')}`, f.details].filter(Boolean).join(' · ') || undefined })),
			...(example.output.quarantined ? [{ label: 'Quarantined', icon: 'i-lucide-shield-alert', value: example.output.quarantined.error }] : []),
		]
	: []

function connectionHelp(integration: string) {
	return {
		ai: 'An AI provider such as OpenAI, Anthropic or Gemini, or a local model through Ollama.',
		ocr: 'The local OCR worker, which runs next to Avenvail, or a hosted OCR service.',
		notify: 'Discord, Slack, Telegram, ntfy, Gotify or Apprise.',
	}[integration] ?? ''
}

function formatDate(date: string) {
	return new Date(`${date}T12:00:00Z`).toLocaleDateString('en', { year: 'numeric', month: 'long', day: 'numeric', timeZone: 'UTC' })
}

const url = `https://avenvail.dev/workflows/${page.slug}`
const title = `${page.title} with Avenvail`
useSeoMeta({
	title,
	description: page.summary,
	ogTitle: title,
	ogDescription: page.summary,
	ogUrl: url,
	ogType: 'article',
	...(page.shot ? { ogImage: `${url}/og.png`, ogImageWidth: 1200, ogImageHeight: 630 } : {}),
	robots: page.published ? undefined : 'noindex',
})
useHead({
	link: [{ rel: 'canonical', href: url }],
	script: [{
		type: 'application/ld+json',
		innerHTML: JSON.stringify([
			{
				'@context': 'https://schema.org',
				'@type': 'BreadcrumbList',
				'itemListElement': [
					{ '@type': 'ListItem', 'position': 1, 'name': 'Avenvail', 'item': 'https://avenvail.dev/' },
					{ '@type': 'ListItem', 'position': 2, 'name': 'Workflow templates', 'item': 'https://avenvail.dev/workflows' },
					{ '@type': 'ListItem', 'position': 3, 'name': page.name, 'item': url },
				],
			},
			{
				'@context': 'https://schema.org',
				'@type': 'TechArticle',
				'headline': page.title,
				'description': page.summary,
				'url': url,
				...(page.lastmod ? { dateModified: page.lastmod } : {}),
				'author': { '@type': 'Organization', 'name': 'Avenvail', 'url': 'https://avenvail.dev' },
				'about': { '@type': 'SoftwareApplication', 'name': 'Avenvail', 'url': 'https://avenvail.dev' },
			},
		]),
	}],
})
</script>
