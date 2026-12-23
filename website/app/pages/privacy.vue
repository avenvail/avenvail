<template>
	<main id="content" class="px-4 pt-12 pb-24 sm:px-6 sm:pt-16 lg:pt-20">
		<article class="mx-auto max-w-(--site-width)">
			<header class="grid gap-8 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-8">
					<SectionLabel index="00">
						Privacy
					</SectionLabel>
					<h1 class="mt-6 text-[2.5rem] leading-[1.02] font-semibold tracking-[-0.04em] text-balance text-highlighted sm:text-6xl">
						No cookies, no personal data.
					</h1>
				</div>
				<p class="text-lg leading-relaxed text-toned lg:col-span-4 lg:self-end">
					What avenvail.dev and docs.avenvail.dev record when you visit, and what they don't.
				</p>
			</header>

			<div class="mt-16 grid gap-x-10 gap-y-14 lg:grid-cols-12">
				<section v-for="(part, i) in sections" :key="part.id" :aria-labelledby="part.id" class="grid gap-4 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<div class="lg:col-span-4">
						<p class="font-mono text-xs text-primary">
							{{ String(i + 1).padStart(2, '0') }}
						</p>
						<h2 :id="part.id" class="mt-2 text-2xl font-semibold tracking-tight text-balance text-highlighted">
							{{ part.title }}
						</h2>
					</div>
					<div class="space-y-5 text-lg leading-relaxed text-toned lg:col-span-7 lg:col-start-6">
						<p v-for="(paragraph, j) in part.body" :key="j">
							{{ paragraph }}
						</p>
					</div>
				</section>
			</div>

			<footer class="mt-20 border-t border-(--ui-border-accented) pt-8">
				<p class="max-w-2xl text-lg leading-relaxed text-toned">
					Questions about this page? Open an issue on <a :href="links.github" class="text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">GitHub</a>.
				</p>
			</footer>
		</article>
	</main>
</template>

<script setup lang="ts">
const { links } = useAppConfig()

const title = 'Privacy: Avenvail'
const description = 'avenvail.dev and docs.avenvail.dev count page views with Umami. No cookies, no personal data, and Do Not Track is respected.'
const url = 'https://avenvail.dev/privacy'

useSeoMeta({ title, description, ogTitle: title, ogDescription: description, ogUrl: url })
useHead({ link: [{ rel: 'canonical', href: url }] })

const sections = [
	{
		id: 'analytics',
		title: 'Page views',
		body: [
			'This site and the documentation count page views with Umami, an open-source analytics tool. For each view it records the page, the site that linked to it, and your browser, operating system, device type and country.',
			'Umami doesn\'t set cookies, doesn\'t store your IP address and can\'t follow you to other sites. If your browser sends Do Not Track, the visit isn\'t counted at all.',
		],
	},
	{
		id: 'why',
		title: 'Why count anything',
		body: [
			'To see which pages people read, where they come from and which docs need work. The numbers are only used for that. They aren\'t shared or sold, and there are no ads.',
		],
	},
	{
		id: 'hosting',
		title: 'Hosting',
		body: [
			'Both sites are static pages served by Cloudflare, which handles each request to deliver the page and keeps short-lived request logs for troubleshooting. There are no accounts, forms or comments here.',
		],
	},
	{
		id: 'app',
		title: 'Avenvail itself',
		body: [
			'This page covers the websites only. The Avenvail you install has no analytics or telemetry and doesn\'t contact us. It talks to the services you connect it to, and if an administrator agrees, it asks GitHub once a day for the number of the latest release, so it can tell administrators about updates.',
			'That request carries nothing about your server or files, though GitHub sees the IP address it comes from. Nothing is sent until an administrator chooses to keep it on in a notice about it. You can turn it off later in Settings › About, or with an environment variable.',
		],
	},
]
</script>
