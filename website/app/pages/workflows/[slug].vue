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
					<WorkflowsRichBlocks :blocks="page.intro" class="mt-5 max-w-3xl text-lg leading-relaxed text-toned" />
					<WorkflowsBadges :page="page" class="mt-6" />
				</div>
				<div class="flex flex-col gap-3 sm:flex-row lg:col-span-4 lg:flex-col lg:items-stretch lg:self-end">
					<UButton :href="`${links.demo}/automations/templates/${page.slug}`" icon="i-lucide-play" label="Open in demo" size="lg" class="justify-center font-semibold" />
					<UButton :href="`/workflows/${page.slug}/template.json`" :download="`${page.slug}.json`" icon="i-lucide-download" label="Download template" color="neutral" variant="outline" size="lg" class="justify-center" />
				</div>
			</header>

			<section v-if="page.example" aria-labelledby="example" class="mt-12 border-t border-(--ui-border-accented) pt-6">
				<div class="flex flex-col gap-2 lg:flex-row lg:items-baseline lg:justify-between">
					<h2 id="example" class="text-2xl font-semibold tracking-tight text-highlighted">
						Example
					</h2>
					<p class="inline-flex items-center gap-1.5 text-toned">
						<UIcon name="i-lucide-badge-check" class="size-4 text-primary" />
						Real run on Avenvail {{ page.example.avenvail }}, {{ formatDate(page.example.date) }}
					</p>
				</div>

				<div class="mt-6 grid items-start gap-6 lg:grid-cols-[minmax(0,32rem)_auto_minmax(0,32rem)] lg:gap-10">
					<figure class="min-w-0">
						<figcaption class="mb-3">
							<span class="text-sm font-semibold tracking-wide text-primary uppercase">Before</span>
							<span class="mt-1 block text-toned">Uploaded as <span class="font-mono text-[0.9375rem] text-highlighted">{{ page.example.input.name }}</span></span>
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
						<a v-else :href="`/workflows/${page.slug}/${page.example.input.file}`" class="inline-flex items-center gap-2 font-medium text-primary hover:underline">
							<UIcon name="i-lucide-file" class="size-4" />
							Open the input file
						</a>
						<p v-if="inputAsset" class="mt-3 text-sm leading-relaxed text-muted">
							{{ inputAsset.source }} By {{ inputAsset.author }}, {{ inputAsset.license }}.
						</p>
					</figure>
					<UIcon name="i-lucide-arrow-right" class="hidden size-6 self-center text-dimmed lg:block" />
					<figure class="min-w-0">
						<figcaption class="mb-3">
							<span class="text-sm font-semibold tracking-wide text-primary uppercase">After</span>
							<span class="mt-1 block text-toned">{{ afterCaption }}</span>
						</figcaption>
						<ShotFrame v-if="!onlyMessages" class="w-fit max-w-full bg-default">
							<img
								:src="`/workflows/${page.slug}/${page.example.screenshot}`"
								:width="shotSize?.width"
								:height="shotSize?.height"
								:alt="`${page.example.input.name} in Avenvail after the workflow ran.`"
								decoding="async"
								class="block h-auto max-w-full"
							>
						</ShotFrame>
						<div v-for="(message, i) in page.example.output.messages ?? []" :key="i" class="rounded-xl border border-default bg-elevated/50 p-5" :class="{ 'mt-4': !onlyMessages }">
							<p class="flex items-center gap-2 text-sm text-muted">
								<UIcon name="i-lucide-bell" class="size-4" />
								Sent to {{ message.to }}
							</p>
							<p class="mt-3 font-semibold text-highlighted">
								{{ message.text.split('\n')[0] }}
							</p>
							<p class="mt-1 leading-relaxed whitespace-pre-wrap text-toned">
								{{ message.text.split('\n').slice(1).join('\n') }}
							</p>
						</div>
					</figure>
				</div>

				<figure v-if="page.example.search" class="mt-8">
					<figcaption class="mb-3 text-toned">
						Search the library for <span class="font-medium text-highlighted">“{{ page.example.search.query }}”</span> and it comes up.
					</figcaption>
					<ShotFrame class="w-fit max-w-full overflow-x-auto! bg-default">
						<img
							:src="`/workflows/${page.slug}/${page.example.search.screenshot}`"
							:width="half(searchSize)?.width"
							:height="half(searchSize)?.height"
							:alt="`Searching the Avenvail library for ${page.example.search.query} finds ${page.example.input.name}.`"
							decoding="async"
							class="block h-auto max-w-none sm:max-w-full"
						>
					</ShotFrame>
				</figure>

				<div class="mt-6 grid gap-x-10 gap-y-4 lg:grid-cols-2">
					<details v-if="!onlyMessages" class="group self-start rounded-xl border border-default">
						<summary class="flex cursor-pointer items-center justify-between gap-3 px-4 py-3 font-medium text-highlighted">
							What the run saved, as text
							<UIcon name="i-lucide-chevron-down" class="size-4 text-muted transition-transform group-open:rotate-180" />
						</summary>
						<dl class="divide-y divide-default border-t border-default px-4">
							<div v-if="page.example.output.name" class="py-3">
								<dt class="text-sm text-muted">
									New name
								</dt>
								<dd class="mt-1 font-mono text-sm text-highlighted">
									{{ page.example.output.name }}
								</dd>
							</div>
							<div v-if="page.example.output.folder" class="py-3">
								<dt class="text-sm text-muted">
									Folder
								</dt>
								<dd class="mt-1 font-mono text-sm text-highlighted">
									{{ page.example.output.folder }}
								</dd>
							</div>
							<div v-if="page.example.output.tags?.length" class="py-3">
								<dt class="text-sm text-muted">
									Tags
								</dt>
								<dd class="mt-1.5 flex flex-wrap gap-1.5">
									<span v-for="tag in page.example.output.tags" :key="tag" class="rounded-md bg-elevated px-2 py-0.5 text-sm text-highlighted">{{ tag }}</span>
								</dd>
							</div>
							<div v-for="field in page.example.output.fields ?? []" :key="field.name" class="py-3">
								<dt class="text-sm text-muted">
									{{ field.name }}
								</dt>
								<dd class="mt-1 text-highlighted">
									{{ field.value }}
								</dd>
							</div>
							<div v-for="attachment in page.example.output.attachments ?? []" :key="attachment.name" class="py-3">
								<dt class="text-sm text-muted">
									{{ attachment.name }} attachment
								</dt>
								<dd class="mt-1.5 max-h-80 overflow-auto rounded-lg bg-elevated p-3 font-mono text-xs leading-relaxed whitespace-pre-wrap text-highlighted">
									{{ attachment.text }}
								</dd>
							</div>
						</dl>
					</details>
					<div class="space-y-2 text-toned">
						<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1">
							<template v-for="item in page.example.configuration" :key="item.label">
								<dt class="text-muted">
									{{ item.label }}
								</dt>
								<dd>{{ item.value }}</dd>
							</template>
						</dl>
						<p class="text-sm leading-relaxed">
							<template v-if="page.ai !== 'none'">
								AI output is from one real run with the models above. Another model, or the same one on another day, can word things differently.
							</template>
							<template v-else>
								Screenshots and text are from a real run, unedited.
							</template>
						</p>
					</div>
				</div>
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
						<ul v-if="required.length" class="mt-3 space-y-4">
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
							Select <strong class="font-semibold text-highlighted">Create workflow</strong>, then <a :href="`${links.docs}/automations/testing`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">test it</a> with a file of your own, publish it and turn it on.
						</li>
					</ol>
					<WorkflowsRichBlocks v-if="page.setup.length" :blocks="page.setup" />
					<p>
						Not in your templates yet? <a :href="`/workflows/${page.slug}/template.json`" :download="`${page.slug}.json`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">Download the template</a> and choose <strong class="font-semibold text-highlighted">Import</strong> on the Workflows page instead.
						<template v-if="page.guide">
							For a longer walkthrough, see <a :href="`${links.docs}${page.guide}`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">the guide in the docs</a>.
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
const shotSize = example?.sizes[example.screenshot]
const searchSize = example?.search ? example.sizes[example.search.screenshot] : undefined
const onlyMessages = !!example?.output.messages?.length && Object.keys(example.output).length === 1
const afterCaption = example ? afterText(example.output) : ''

function half(size?: { width: number, height: number }) {
	return size && { width: Math.round(size.width / 2), height: Math.round(size.height / 2) }
}

function afterText(output: NonNullable<typeof example>['output']) {
	const parts = [
		output.name && 'a new name',
		output.folder && 'its folder',
		output.tags?.length && 'tags',
		output.fields?.length && (output.fields.length > 1 ? 'fields' : 'a field'),
		...(output.attachments ?? []).map(a => `its ${a.name} attachment`),
	].filter(Boolean) as string[]
	const list = parts.length > 1 ? `${parts.slice(0, -1).join(', ')} and ${parts.at(-1)}` : parts[0]
	const sent = output.messages?.length ? (parts.length ? 'And the message it sent.' : 'The message it sent, word for word.') : ''
	return list ? `The same file in Avenvail, with ${list}. ${sent}`.trim() : sent || 'The same file in Avenvail.'
}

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
