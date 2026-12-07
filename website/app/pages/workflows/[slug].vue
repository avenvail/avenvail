<template>
	<main v-if="page" id="content" class="px-4 pt-10 pb-24 sm:px-6 sm:pt-14 lg:pt-16">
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
						<p class="text-sm font-medium text-muted">
							{{ categories[page.category] }}
						</p>
					</div>
					<h1 class="mt-5 text-4xl leading-[1.05] font-semibold tracking-[-0.035em] text-balance text-highlighted sm:text-5xl">
						{{ page.title }}
					</h1>
					<p class="mt-5 max-w-3xl text-lg leading-relaxed text-toned">
						{{ page.summary }}
					</p>
					<WorkflowsBadges :page="page" class="mt-6" />
				</div>
				<div class="flex flex-col gap-3 sm:flex-row lg:col-span-4 lg:flex-col lg:items-stretch lg:self-end">
					<UButton :href="`/workflows/${page.slug}/template.json`" :download="`${page.slug}.json`" icon="i-lucide-download" label="Download template" size="lg" class="justify-center font-semibold" />
					<UButton :href="`${links.demo}/automations/templates/${page.slug}`" icon="i-lucide-play" label="Open in demo" color="neutral" variant="outline" size="lg" class="justify-center" />
				</div>
			</header>

			<div class="mt-14 grid gap-x-10 gap-y-14 lg:grid-cols-12">
				<section aria-labelledby="problem" class="grid gap-4 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<h2 id="problem" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
						The problem
					</h2>
					<WorkflowsRichBlocks :blocks="page.problem" class="text-lg leading-relaxed text-toned lg:col-span-7 lg:col-start-6" />
				</section>

				<section aria-labelledby="how" class="grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<div class="lg:col-span-5">
						<h2 id="how" class="text-2xl font-semibold tracking-tight text-highlighted">
							What it does
						</h2>
						<ol class="mt-5 space-y-3">
							<li v-for="(step, i) in page.overview" :key="i" class="flex gap-3 leading-relaxed text-toned">
								<span class="mt-0.5 font-mono text-xs text-primary">{{ String(i + 1).padStart(2, '0') }}</span>
								<span>{{ step }}</span>
							</li>
						</ol>
					</div>
					<figure v-if="page.shot" class="lg:col-span-6 lg:col-start-7">
						<ShotFrame class="dark mx-auto w-fit">
							<img
								:src="`/workflows/${page.slug}/canvas.webp`"
								:srcset="`/workflows/${page.slug}/canvas.webp ${page.shot.width}w, /workflows/${page.slug}/canvas@2x.webp ${page.shot.width * 2}w`"
								:sizes="`${page.shot.width}px`"
								:width="page.shot.width"
								:height="page.shot.height"
								:alt="`The ${page.name} workflow in the Avenvail editor: ${page.overview.join(' ')}`"
								loading="lazy"
								decoding="async"
								class="block h-auto max-w-full"
							>
						</ShotFrame>
						<figcaption class="mx-auto mt-3 max-w-sm text-center text-sm text-muted">
							Its steps in Avenvail. <a :href="`${links.demo}/automations/templates/${page.slug}`" class="font-medium text-primary hover:underline">Open it in the demo</a> to look at each step's settings.
						</figcaption>
					</figure>
				</section>

				<section v-if="page.example" aria-labelledby="example" class="border-t border-(--ui-border-accented) pt-6 lg:col-span-12">
					<div class="flex flex-col gap-2 lg:flex-row lg:items-baseline lg:justify-between">
						<h2 id="example" class="text-2xl font-semibold tracking-tight text-highlighted">
							Example run
						</h2>
						<p class="inline-flex items-center gap-1.5 text-sm text-toned">
							<UIcon name="i-lucide-badge-check" class="size-4 text-primary" />
							Verified on Avenvail {{ page.example.avenvail }}, {{ formatDate(page.example.date) }}
						</p>
					</div>
					<div class="mt-6 grid gap-4 lg:grid-cols-2">
						<div class="min-w-0 rounded-xl border border-default p-5">
							<p class="text-xs font-medium tracking-wide text-muted uppercase">
								Input
							</p>
							<p class="mt-2 truncate font-mono text-sm text-highlighted">
								{{ page.example.input.name }}
							</p>
							<img
								v-if="page.example.input.type.startsWith('image/')"
								:src="`/workflows/${page.slug}/${page.example.input.file}`"
								:alt="exampleAlt"
								loading="lazy"
								decoding="async"
								class="mt-4 block h-auto w-full rounded-lg border border-default"
							>
							<a v-else :href="`/workflows/${page.slug}/${page.example.input.file}`" class="mt-4 inline-flex items-center gap-2 font-medium text-primary hover:underline">
								<UIcon name="i-lucide-file" class="size-4" />
								Open the input file
							</a>
							<p v-if="inputAsset" class="mt-3 text-xs leading-relaxed text-muted">
								{{ inputAsset.source }} By {{ inputAsset.author }}, {{ inputAsset.license }}.
							</p>
						</div>
						<div class="min-w-0 rounded-xl border border-default p-5">
							<p class="text-xs font-medium tracking-wide text-muted uppercase">
								Result
							</p>
							<dl class="mt-2 divide-y divide-default">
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
								<div v-for="(message, i) in page.example.output.messages ?? []" :key="i" class="py-3">
									<dt class="text-sm text-muted">
										Sent to {{ message.to }}
									</dt>
									<dd class="mt-1.5 rounded-lg bg-elevated p-3 text-sm leading-relaxed whitespace-pre-wrap text-highlighted">
										{{ message.text }}
									</dd>
								</div>
							</dl>
						</div>
					</div>
					<div class="mt-4 grid gap-4 text-sm text-toned lg:grid-cols-2">
						<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5">
							<template v-for="item in page.example.configuration" :key="item.label">
								<dt class="text-muted">
									{{ item.label }}
								</dt>
								<dd>{{ item.value }}</dd>
							</template>
						</dl>
						<p v-if="page.ai !== 'none'" class="leading-relaxed">
							AI output is from one real run with the model above. Another model, or the same one on another day, can word things differently.
						</p>
						<p v-else class="leading-relaxed">
							Copied from a real run, unedited.
						</p>
					</div>
				</section>

				<section aria-labelledby="needs" class="grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<h2 id="needs" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
						What you need
					</h2>
					<div class="space-y-8 lg:col-span-7 lg:col-start-6">
						<div>
							<h3 class="font-medium text-highlighted">
								Connections
							</h3>
							<ul v-if="page.connections.length" class="mt-3 divide-y divide-default border-y border-default">
								<li v-for="c in page.connections" :key="c.key" class="flex gap-3 py-3">
									<UIcon :name="integrations[c.integration]?.icon ?? 'i-lucide-plug'" class="mt-0.5 size-5 shrink-0 text-toned" />
									<div>
										<p class="text-highlighted">
											{{ c.name }}<span v-if="!c.required" class="text-muted"> (optional)</span>
										</p>
										<p class="text-sm leading-relaxed text-toned">
											{{ c.description ?? connectionHelp(c.integration) }}
											<a :href="`${links.docs}${integrations[c.integration]?.docs ?? '/connections'}`" class="font-medium text-primary hover:underline">Set one up</a>
										</p>
									</div>
								</li>
							</ul>
							<p v-else class="mt-2 text-toned">
								None. Everything runs inside Avenvail.
							</p>
						</div>
						<div v-if="page.creates.length">
							<h3 class="font-medium text-highlighted">
								Folders, tags and fields
							</h3>
							<p class="mt-1 text-sm text-toned">
								Choose existing ones while adding the template, or let it create them.
							</p>
							<ul class="mt-3 divide-y divide-default border-y border-default">
								<li v-for="r in page.creates" :key="r.name" class="flex items-baseline justify-between gap-4 py-2.5">
									<span class="text-highlighted">{{ r.name }}</span>
									<span class="text-sm text-muted">{{ resourceTypes[r.type] }}</span>
								</li>
							</ul>
						</div>
						<div v-if="page.settings.length">
							<h3 class="font-medium text-highlighted">
								Settings
							</h3>
							<ul class="mt-3 divide-y divide-default border-y border-default">
								<li v-for="s in page.settings" :key="s.name" class="py-2.5">
									<p class="flex items-baseline justify-between gap-4">
										<span class="text-highlighted">{{ s.name }}</span>
										<span class="text-sm text-muted">{{ s.value ? `Default: ${s.value}` : 'Empty by default' }}</span>
									</p>
									<p v-if="s.description" class="text-sm text-toned">
										{{ s.description }}
									</p>
								</li>
							</ul>
						</div>
					</div>
				</section>

				<section aria-labelledby="setup" class="grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<h2 id="setup" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
						Set it up
					</h2>
					<div class="space-y-5 leading-relaxed text-toned lg:col-span-7 lg:col-start-6">
						<ol class="list-decimal space-y-2.5 ps-5 marker:text-primary">
							<li class="ps-1">
								<a :href="`/workflows/${page.slug}/template.json`" :download="`${page.slug}.json`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">Download the template</a>.
							</li>
							<li class="ps-1">
								In Avenvail, open <strong class="font-semibold text-highlighted">Workflows</strong>, choose <strong class="font-semibold text-highlighted">Import</strong> and pick the file.
							</li>
							<li class="ps-1">
								Choose a connection for each one it needs, and existing folders, tags or fields or new ones. Then choose <strong class="font-semibold text-highlighted">Create workflow</strong>. It's added as a draft.
							</li>
							<li class="ps-1">
								<a :href="`${links.docs}/automations/testing`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">Test it</a> with a file of your own, then publish it and turn it on.
							</li>
						</ol>
						<WorkflowsRichBlocks v-if="page.setup.length" :blocks="page.setup" />
						<p v-if="page.guide">
							For a longer walkthrough, see the guide <a :href="`${links.docs}${page.guide}`" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">in the docs</a>.
						</p>
					</div>
				</section>

				<section aria-labelledby="yours" class="grid gap-6 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<h2 id="yours" class="text-2xl font-semibold tracking-tight text-highlighted lg:col-span-4">
						Make it yours
					</h2>
					<WorkflowsRichBlocks :blocks="page.makeItYours" class="leading-relaxed text-toned lg:col-span-7 lg:col-start-6" />
				</section>

				<aside aria-labelledby="new" class="grid gap-6 rounded-xl bg-muted p-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10 lg:p-8">
					<div class="lg:col-span-7">
						<h2 id="new" class="text-xl font-semibold tracking-tight text-highlighted">
							New to Avenvail?
						</h2>
						<p class="mt-2 leading-relaxed text-toned">
							Avenvail is a self-hosted file library with workflows, open source under the AGPL. It runs with Docker on your own server.
						</p>
					</div>
					<div class="flex flex-wrap items-start gap-3 lg:col-span-4 lg:col-start-9 lg:justify-end">
						<UButton to="/#install" label="Install Avenvail" class="font-semibold" />
						<UButton :href="links.demo" label="Try the demo" color="neutral" variant="outline" />
					</div>
				</aside>

				<section v-if="related.length" aria-labelledby="related" class="border-t border-(--ui-border-accented) pt-6 lg:col-span-12">
					<h2 id="related" class="text-2xl font-semibold tracking-tight text-highlighted">
						Related templates
					</h2>
					<ul class="mt-6 grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
						<li v-for="other in related" :key="other.slug" class="flex">
							<WorkflowsCard :page="other" class="w-full" />
						</li>
					</ul>
				</section>
			</div>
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
const resourceTypes = { folder: 'Folder', tag: 'Tag', field: 'Field' }
const exampleAlt = `The input file, ${page.example?.input.name}.`
const inputAsset = page.example ? page.example.assets[page.example.input.file] : undefined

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
