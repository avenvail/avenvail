<template>
	<main id="content">
		<section class="px-4 pt-12 sm:px-6 sm:pt-16 lg:pt-20">
			<div class="mx-auto max-w-(--site-wide)">
				<p class="mb-8 text-sm font-medium text-muted xl:hidden">
					Open-source, self-hosted file library
				</p>
				<div class="grid gap-8 lg:grid-cols-12 lg:items-end lg:gap-10">
					<h1 class="text-[2.75rem] leading-[0.98] font-semibold tracking-[-0.045em] text-balance text-highlighted sm:text-6xl lg:col-span-8 lg:text-[4.5rem] xl:text-[5rem]">
						Simple to start. Powerful by choice.
					</h1>
					<div class="lg:col-span-4 lg:pb-1">
						<p class="text-xl leading-snug text-highlighted sm:text-[1.375rem]">
							Upload, organize, share and automate your files in one lightweight, self-hosted app. Use it as a simple file uploader, a searchable library, or a powerful automation platform.
						</p>
						<div class="mt-7 flex flex-wrap items-center gap-3">
							<UButton href="#install" label="Install Avenvail" size="xl" class="px-5 font-semibold" />
							<UButton :href="links.demo" label="Try the live demo" color="neutral" variant="outline" size="xl" />
						</div>
					</div>
				</div>

				<div class="mt-10 flex flex-col gap-4 border-t border-(--ui-border-accented) pt-5 sm:mt-12 lg:flex-row lg:items-baseline lg:justify-between">
					<ul class="flex flex-wrap gap-x-6 gap-y-2 text-toned">
						<li v-for="fact in facts" :key="fact" class="inline-flex items-center gap-2">
							<UIcon name="i-lucide-check" class="size-4 shrink-0 text-primary" />{{ fact }}
						</li>
					</ul>
					<p class="font-medium text-highlighted">
						From Docker to ShareX uploads in under a minute. <a href="#install-video" class="text-primary hover:underline">Watch it</a>
					</p>
				</div>

				<div class="mt-6 sm:mt-8">
					<ShotFrame class="shadow-[0_16px_40px_-28px_rgb(0_0_0/0.3)] dark:shadow-none">
						<ProductShot name="library" alt="All files in the Avenvail library: screenshots, receipts, photos, posters and a PDF, with a hardware receipt selected and its tags, Merchant, Receipt date and Total fields in the inspector." :width="1440" :height="900" sizes="(min-width: 85rem) 85rem, 100vw" :small="{ name: 'library-small', width: 390, height: 640 }" eager />
					</ShotFrame>
				</div>
			</div>
		</section>

		<section aria-labelledby="uses" class="border-t border-default px-4 pt-16 pb-4 sm:px-6 lg:pt-20">
			<div class="mx-auto max-w-(--site-width)">
				<h2 id="uses" class="text-3xl font-semibold tracking-tight text-highlighted sm:text-[2.75rem] sm:leading-[1.08]">
					Use it for one thing, or all of it.
				</h2>
				<dl class="mt-10 border-b border-default">
					<div v-for="use in uses" :key="use.title" class="grid gap-2 border-t border-default py-6 sm:grid-cols-[16rem_1fr_auto] sm:items-baseline sm:gap-8">
						<dt class="text-lg font-medium text-highlighted">
							{{ use.title }}
						</dt>
						<dd class="leading-relaxed text-toned">
							{{ use.text }}
						</dd>
						<dd>
							<a :href="use.href" class="font-medium whitespace-nowrap text-primary hover:underline">{{ use.link }}</a>
						</dd>
					</div>
				</dl>
			</div>
		</section>

		<section id="share" aria-labelledby="sharing" class="scroll-mt-16 px-4 pt-20 pb-20 sm:px-6 lg:pt-28 lg:pb-24">
			<div class="mx-auto grid max-w-(--site-width) gap-12 lg:grid-cols-12 lg:items-center lg:gap-10">
				<div class="lg:col-span-4">
					<SectionLabel index="01">
						Upload and share
					</SectionLabel>
					<h2 id="sharing" class="mt-5 text-3xl font-semibold tracking-tight text-highlighted sm:text-[2.75rem] sm:leading-[1.08]">
						Fast uploads, links you control
					</h2>
					<p class="mt-5 text-lg leading-relaxed text-toned">
						Send files from <a :href="links.sharex" class="font-medium text-primary hover:underline">ShareX</a>, Flameshot, your phone, the browser, or the API. If a large upload drops halfway through, it picks up where it left off.
					</p>
					<p class="mt-4 text-lg leading-relaxed text-toned">
						Every file can have an unlisted share link with a preview page, plus your own title, description, and accent color for Discord or Slack embeds. Lock a link with a password, cap the download count, set an expiry date, or revoke it whenever you're done.
					</p>
					<p class="mt-4 text-lg leading-relaxed text-toned">
						Pasted code gets a highlighted page, long URLs get short links, and upload requests let people without an account send you files.
					</p>
				</div>
				<div class="relative sm:pe-24 lg:col-span-8 lg:pe-28">
					<figure>
						<figcaption class="mb-2 flex items-center gap-2 text-sm text-muted">
							<UIcon name="i-lucide-globe" class="size-4" />What the recipient sees
						</figcaption>
						<ShotFrame>
							<ProductShot name="share-page" alt="A public share page showing the Night Market poster with its name, size and a Download button." :width="shareSize.width" :height="shareSize.height" sizes="(min-width: 75rem) 46rem, 100vw" />
						</ShotFrame>
					</figure>
					<figure class="absolute top-16 right-0 hidden w-36 sm:block lg:w-40">
						<ShotFrame class="ring-[6px] ring-(--ui-bg) shadow-[0_12px_32px_-16px_rgb(0_0_0/0.35)]">
							<ProductShot name="mobile-library" alt="The owner's Design inspiration folder on a phone." :width="390" :height="844" sizes="10rem" />
						</ShotFrame>
						<figcaption class="mt-2 flex items-center gap-2 text-sm text-muted">
							<UIcon name="i-lucide-lock" class="size-4" />Your library
						</figcaption>
					</figure>
				</div>
			</div>
		</section>

		<section id="organize" aria-labelledby="library" class="scroll-mt-16 px-4 pt-20 pb-20 sm:px-6 lg:pt-28 lg:pb-24">
			<div class="mx-auto max-w-(--site-width)">
				<SectionLabel index="02">
					Organize and find
				</SectionLabel>
				<div class="mt-5 grid gap-6 lg:grid-cols-12 lg:gap-10">
					<h2 id="library" class="text-3xl font-semibold tracking-tight text-balance text-highlighted sm:text-[2.75rem] sm:leading-[1.08] lg:col-span-6">
						Keep your library sorted and searchable
					</h2>
					<p class="text-lg leading-relaxed text-toned lg:col-span-5 lg:col-start-8 lg:pt-1">
						Use folders and tags for structure, then add custom typed fields when you want to track specifics like a merchant name, a due date, or a rating.
					</p>
				</div>

				<p class="mt-12 inline-flex max-w-full items-center gap-2.5 rounded-lg border border-(--ui-border-accented) bg-default px-4 py-2.5 font-mono text-base text-highlighted shadow-xs">
					<UIcon name="i-lucide-search" class="size-[1.125rem] shrink-0 text-toned" />tag:receipts total&gt;25
				</p>
				<div class="mt-3 grid gap-10 lg:grid-cols-[minmax(0,1fr)_22.5rem] lg:items-start lg:gap-8">
					<figure class="min-w-0">
						<ShotFrame>
							<ProductShot name="search" alt="Search results for tag:receipts total>25: the query becomes two filter chips, Tag: receipts and Total > 25, and two receipts match." :width="searchSize.width" :height="searchSize.height" sizes="(min-width: 75rem) 51rem, 100vw" />
						</ShotFrame>
						<figcaption class="mt-3 text-toned">
							Search across filenames, tags, folders, file types, custom fields, and text inside your documents. Query terms turn into filter chips you can adjust right in the bar.
						</figcaption>
					</figure>
					<figure>
						<ShotFrame class="mx-auto max-w-[22.5rem]">
							<ProductShot name="inspector" alt="The inspector for a receipt image: the tags garden and receipts, the fields Merchant, Receipt date and Total, and an OCR text attachment." :width="360" :height="542" sizes="22.5rem" />
						</ShotFrame>
						<figcaption class="mx-auto mt-3 max-w-[22.5rem] text-toned">
							Opening a matching receipt shows its tags, its merchant, date, and total fields, and the OCR text read from the image.
						</figcaption>
					</figure>
				</div>
				<dl class="mt-14 grid gap-x-8 gap-y-6 sm:grid-cols-2 lg:grid-cols-4">
					<div v-for="item in library" :key="item.title" class="border-t border-(--ui-border-accented) pt-4">
						<dt class="text-lg font-medium text-highlighted">
							{{ item.title }}
						</dt>
						<dd class="mt-1.5 leading-relaxed text-toned">
							{{ item.text }}
						</dd>
					</div>
				</dl>
			</div>
		</section>

		<section id="automate" aria-labelledby="workflows" class="scroll-mt-16 dark bg-muted px-4 py-20 text-default sm:px-6 lg:py-28 border-y border-default">
			<div class="mx-auto max-w-(--site-wide)">
				<SectionLabel index="03">
					Automate
				</SectionLabel>
				<div class="mt-5 grid gap-6 lg:grid-cols-12 lg:gap-10">
					<h2 id="workflows" class="text-4xl leading-[1.04] font-semibold tracking-[-0.035em] text-balance text-highlighted sm:text-5xl lg:col-span-7 lg:text-[3.5rem]">
						Let workflows handle the busywork
					</h2>
					<p class="text-lg leading-relaxed text-default lg:col-span-4 lg:col-start-9 lg:self-end">
						Wire up steps in a visual editor to handle routine cleanup and routing. Workflows can run on upload, after processing finishes, when a tag or field changes, on a schedule, when an email arrives, from an inbound webhook, or whenever you trigger them manually.
					</p>
				</div>

				<ShotFrame class="mt-10 lg:mt-12">
					<ProductShot name="editor" theme="dark" alt="The workflow editor showing Organize screenshots: File uploaded, then a Condition on the file name. True goes to Rename and Move to folder, false goes to Add tags." :width="1440" :height="480" :small="{ name: 'editor-small', width: 685, height: 219 }" sizes="(min-width: 85rem) 85rem, 100vw" />
				</ShotFrame>

				<div class="mt-16 lg:mt-20">
					<div class="mb-6 flex flex-col gap-2 lg:mb-8 lg:flex-row lg:items-baseline lg:gap-8">
						<h3 class="text-2xl font-semibold tracking-tight text-highlighted">
							A few real examples
						</h3>
						<p class="text-toned">
							Each one uses Avenvail's built-in steps, matching the guides in the docs. You can also <a :href="links.demo" class="font-medium text-primary hover:underline">build one in the demo</a> right in your browser.
						</p>
						<p v-if="workflows.length" class="text-toned">
							<NuxtLink to="/workflows" class="font-medium text-primary hover:underline">Browse workflow templates</NuxtLink>
						</p>
					</div>
					<WorkflowExplainer />
				</div>

				<div class="mt-16 grid gap-10 lg:mt-20 lg:grid-cols-12 lg:gap-8">
					<div class="lg:col-span-4">
						<h3 class="text-2xl font-semibold tracking-tight text-highlighted">
							Test first, inspect every run
						</h3>
						<dl class="mt-6 space-y-5">
							<div v-for="fact in runFacts" :key="fact.title">
								<dt class="font-medium text-highlighted">
									{{ fact.title }}
								</dt>
								<dd class="mt-1 leading-relaxed text-toned">
									{{ fact.text }}
								</dd>
							</div>
						</dl>
						<p class="mt-8 border-t border-default pt-6 leading-relaxed text-toned">
							AI steps are optional. Connect a hosted provider or a local model to classify, extract, describe, and tag files, or leave AI unconnected.
							<a :href="`${links.docs}/ai`" class="font-medium text-primary hover:underline">About AI steps</a>
						</p>
						<p class="mt-4 leading-relaxed text-toned">
							Video steps run on the optional media worker. Compress, convert, trim, and resize videos, pull out the audio or a frame, or make GIFs.
							<a :href="`${links.docs}/media/video-steps`" class="font-medium text-primary hover:underline">About video steps</a>
						</p>
					</div>
					<ShotFrame class="self-start lg:col-span-8">
						<ProductShot name="run" theme="dark" alt="A finished run of Back up photos: Trigger, Load content, Compress image, Remove image metadata and Copy to WebDAV all succeeded, with timings, and the last step's outputs show the path of the copy on the Home NAS." :width="runSize.width" :height="runSize.height" :small="{ name: 'run-small', width: 440, height: 408 }" sizes="(min-width: 85rem) 56rem, 100vw" />
					</ShotFrame>
				</div>
			</div>
		</section>

		<section aria-labelledby="moving-parts" class="px-4 pt-20 sm:px-6 lg:pt-28">
			<div class="mx-auto grid max-w-(--site-width) gap-6 lg:grid-cols-12 lg:gap-10">
				<h2 id="moving-parts" class="text-3xl font-semibold tracking-tight text-balance text-highlighted sm:text-[2.75rem] sm:leading-[1.08] lg:col-span-6">
					Turn on extras only when you need them
				</h2>
				<div class="lg:col-span-5 lg:col-start-8 lg:pt-1">
					<p class="text-lg leading-relaxed text-toned">
						Out of the box, you get uploading, sharing, folders, tags, search, and rule-based workflows. <a :href="`${links.docs}/ai`" class="font-medium text-primary hover:underline">AI connections</a>, the <a :href="`${links.docs}/ocr`" class="font-medium text-primary hover:underline">OCR</a>, <a :href="`${links.docs}/media`" class="font-medium text-primary hover:underline">media</a> and <a :href="`${links.docs}/transcription`" class="font-medium text-primary hover:underline">transcription</a> workers, and <a :href="`${links.docs}/assistants`" class="font-medium text-primary hover:underline">assistant access through MCP</a> are opt-in and stay off until you enable them.
					</p>
				</div>
			</div>
		</section>

		<section aria-labelledby="integrations" class="px-4 pt-16 pb-16 sm:px-6 lg:pt-24 lg:pb-20">
			<div class="mx-auto max-w-(--site-width)">
				<div class="grid gap-4 lg:grid-cols-12 lg:items-end lg:gap-10">
					<div class="lg:col-span-7">
						<SectionLabel index="04">
							Integrations
						</SectionLabel>
						<h2 id="integrations" class="mt-5 text-3xl font-semibold tracking-tight text-highlighted sm:text-[2.75rem] sm:leading-[1.08]">
							Works with what you already run
						</h2>
					</div>
					<p class="text-toned lg:col-span-4 lg:col-start-9">
						Service URLs and secrets live in one place and are stored encrypted. <a :href="`${links.docs}/connections`" class="font-medium text-primary hover:underline">See every connection</a>
					</p>
				</div>
				<dl class="mt-10 border-b border-default lg:mt-12">
					<div v-for="group in integrations" :key="group.title" class="grid gap-3 border-t border-default py-6 sm:grid-cols-[10rem_1fr] sm:gap-8 lg:grid-cols-[14rem_1fr]">
						<dt class="text-sm font-medium text-toned sm:pt-0.5">
							{{ group.title }}
						</dt>
						<dd>
							<ul class="flex flex-wrap items-center gap-x-7 gap-y-3">
								<li v-for="item in group.items" :key="item.name" class="inline-flex items-center gap-2.5 text-base font-medium text-highlighted sm:text-[1.0625rem]">
									<UIcon :name="item.icon" class="size-5 shrink-0 text-toned" />{{ item.name }}
								</li>
							</ul>
						</dd>
					</div>
				</dl>
			</div>
		</section>

		<section id="install" aria-labelledby="install-heading" class="scroll-mt-16 border-t border-default bg-muted px-4 py-20 sm:px-6 lg:py-24">
			<div class="mx-auto grid max-w-(--site-width) gap-12 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-5">
					<SectionLabel index="05">
						Self-hosting
					</SectionLabel>
					<h2 id="install-heading" class="mt-5 text-4xl font-semibold tracking-[-0.035em] text-highlighted sm:text-5xl">
						Install Avenvail
					</h2>
					<p class="mt-5 text-lg leading-relaxed text-toned">
						All you need is a machine that runs Docker Compose, Docker Desktop on Windows or macOS included. It's one container and one data volume. Avenvail is free and open source under the <a :href="links.license" class="font-medium text-primary hover:underline">AGPL-3.0</a> license. The install guide walks from these two files to your first login and HTTPS behind a reverse proxy.
					</p>
					<div class="mt-8 flex flex-wrap items-center gap-3">
						<UButton :href="links.install" label="Read the installation guide" trailing-icon="i-lucide-arrow-right" size="xl" class="px-5 font-semibold" />
					</div>
					<p class="mt-8 rounded-lg border border-default bg-default px-4 py-3 text-highlighted">
						Coming from Zipline or XBackBone? <a :href="links.importing" class="font-medium text-primary hover:underline">Import your files and keep your existing links working</a>
					</p>
					<ul class="mt-6 space-y-3 text-toned">
						<li>
							On a home server? Install on <a :href="`${links.docs}/self-hosting/unraid`" class="font-medium text-primary hover:underline">Unraid</a> or <a :href="`${links.docs}/self-hosting/casaos`" class="font-medium text-primary hover:underline">CasaOS</a>
						</li>
						<li>
							Choosing a ShareX server? <a :href="links.comparisons" class="font-medium text-primary hover:underline">Compare Avenvail with Zipline, XBackBone and others</a>
						</li>
					</ul>
					<p class="mt-10 max-w-[30rem] border-t border-(--ui-border-accented) pt-6 text-sm leading-relaxed text-muted">
						Avenvail is in active development, so minor releases can change things.
						Check the <a :href="links.releases" class="underline underline-offset-4 hover:text-highlighted">release notes</a> and <a :href="links.upgrades" class="underline underline-offset-4 hover:text-highlighted">upgrade guide</a> before updating.
					</p>
				</div>
				<div class="min-w-0 lg:col-span-6 lg:col-start-7">
					<CodeBlock filename="compose.yaml" :code="compose" />
					<CodeBlock filename=".env" :code="env" class="mt-3" />
				</div>
				<figure id="install-video" class="scroll-mt-20 lg:col-span-12">
					<ShotFrame>
						<video src="/media/install-under-a-minute.mp4" poster="/media/install-under-a-minute.webp" width="1920" height="1080" controls muted playsinline preload="none" class="block h-auto w-full" aria-label="Screen recording: an empty folder, the two curl commands, docker compose up, the setup wizard, importing the ShareX config and a first upload, with a stopwatch reaching 57 seconds." />
					</ShotFrame>
					<figcaption class="mt-3 text-toned">
						One unedited take on Windows with Docker Desktop: from an empty folder, including the image download, to a successful local ShareX upload in 57 seconds.
					</figcaption>
				</figure>
				<dl class="grid gap-x-10 gap-y-6 sm:grid-cols-2 lg:col-span-12 lg:grid-cols-3">
					<div v-for="row in spec" :key="row.label" class="border-t border-(--ui-border-accented) pt-4">
						<dt class="text-sm text-muted">
							{{ row.label }}
						</dt>
						<dd class="mt-1 text-highlighted">
							{{ row.value }}
						</dd>
					</div>
				</dl>
			</div>
		</section>
	</main>
</template>

<script setup lang="ts">
import workflows from '#workflow-library'

const { links } = useAppConfig()

const facts = ['One Docker container', 'No external database', 'About 190 MB idle RAM']

const uses = [
	{ title: 'Upload and share', text: 'Host screenshots, videos, and documents with ShareX support, share links, and upload requests.', link: 'Uploading and sharing', href: '#share' },
	{ title: 'Organize and search', text: 'Sort files with folders, tags, and custom fields, and search the text inside them.', link: 'The library', href: '#organize' },
	{ title: 'Automate routine steps', text: 'Build visual workflows that rename, tag, organize, and route files automatically.', link: 'Workflows', href: '#automate' },
]

const library = [
	{ title: 'Folders and tags', text: 'Nest folders, tag files, bulk-select items to move or tag at once, and recover deleted files from Trash for 30 days.' },
	{ title: 'Custom fields', text: 'Add text, number, date, choice, list, link, or yes/no fields to your files. Every field is searchable.' },
	{ title: 'Attachments', text: 'Store notes and extracted text alongside a file, including OCR output, transcripts of recordings, and text read from PDFs and Office files on upload.' },
	{ title: 'Previews', text: 'Generates thumbnails for images, PDFs, and videos, text previews for documents, and duration and codec info for video and audio. Open photos, PDFs, Word docs, video, audio, and text in a full-screen viewer.' },
]

const searchSize = { width: 623, height: 421 }
const runSize = { width: 960, height: 674 }
const shareSize = { width: 1104, height: 775 }

const runFacts = [
	{ title: 'Test before you publish', text: 'Run a draft against a real file first to check what each step outputs.' },
	{ title: 'Every run is logged', text: 'Inspect status, timings, settings, and outputs for every step.' },
	{ title: 'Process uploads before saving', text: 'Intake workflows run before a file enters your library. Anything that fails waits in Quarantine.' },
]

const integrations = [
	{ title: 'Uploading', items: [
		{ name: 'ShareX', icon: 'i-simple-icons-sharex' },
		{ name: 'Any browser', icon: 'i-lucide-globe' },
		{ name: 'Your phone\'s share sheet', icon: 'i-lucide-smartphone' },
		{ name: 'Flameshot, Spectacle and ishare', icon: 'i-lucide-camera' },
		{ name: 'HTTP API with scoped tokens', icon: 'i-lucide-braces' },
		{ name: 'Watched folders for Syncthing, scanners and rclone', icon: 'i-lucide-folder-sync' },
		{ name: 'Email from Gmail or another IMAP inbox', icon: 'i-lucide-mail-open' },
	] },
	{ title: 'Send files to', items: [
		{ name: 'Immich', icon: 'i-simple-icons-immich' },
		{ name: 'Paperless-ngx', icon: 'i-simple-icons-paperlessngx' },
		{ name: 'Nextcloud', icon: 'i-simple-icons-nextcloud' },
		{ name: 'Synology', icon: 'i-lucide-server' },
		{ name: 'Any WebDAV server', icon: 'i-lucide-hard-drive-upload' },
		{ name: 'Cloudflare R2', icon: 'i-simple-icons-cloudflare' },
		{ name: 'Backblaze B2', icon: 'i-simple-icons-backblaze' },
		{ name: 'MinIO', icon: 'i-simple-icons-minio' },
		{ name: 'Any S3-compatible bucket', icon: 'i-lucide-database' },
		{ name: 'Telegram and Slack chats', icon: 'i-lucide-message-square' },
		{ name: 'Webhooks', icon: 'i-lucide-webhook' },
	] },
	{ title: 'Notifications and email', items: [
		{ name: 'Discord', icon: 'i-simple-icons-discord' },
		{ name: 'Telegram', icon: 'i-simple-icons-telegram' },
		{ name: 'Slack', icon: 'i-simple-icons-slack' },
		{ name: 'ntfy', icon: 'i-simple-icons-ntfy' },
		{ name: 'Gotify', icon: 'i-lucide-bell-ring' },
		{ name: 'Apprise', icon: 'i-lucide-megaphone' },
		{ name: 'Email over SMTP, Resend, SendGrid, Mailgun and more', icon: 'i-lucide-mail' },
		{ name: 'Home Assistant notifications, calendars, to-dos and camera snapshots', icon: 'i-simple-icons-homeassistant' },
	] },
	{ title: 'AI (optional)', items: [
		{ name: 'Ollama', icon: 'i-simple-icons-ollama' },
		{ name: 'LM Studio', icon: 'i-simple-icons-lmstudio' },
		{ name: 'OpenAI', icon: 'i-simple-icons-openai' },
		{ name: 'Anthropic', icon: 'i-simple-icons-anthropic' },
		{ name: 'Google Gemini', icon: 'i-simple-icons-googlegemini' },
		{ name: 'OpenRouter', icon: 'i-simple-icons-openrouter' },
		{ name: 'Cloudflare Workers AI', icon: 'i-simple-icons-cloudflareworkers' },
		{ name: 'Claude, ChatGPT, Cursor and VS Code over MCP, off by default', icon: 'i-lucide-bot' },
	] },
	{ title: 'Text recognition', items: [
		{ name: 'Avenvail OCR, on your own server', icon: 'i-lucide-scan-text' },
		{ name: 'Google Cloud Vision', icon: 'i-simple-icons-googlecloud' },
		{ name: 'Azure Document Intelligence', icon: 'i-simple-icons-microsoftazure' },
		{ name: 'Amazon Textract', icon: 'i-simple-icons-amazonwebservices' },
		{ name: 'Mistral OCR', icon: 'i-simple-icons-mistralai' },
		{ name: 'LlamaParse', icon: 'i-lucide-file-search' },
	] },
	{ title: 'Transcription (optional)', items: [
		{ name: 'Avenvail Transcription with whisper.cpp, on your own server', icon: 'i-lucide-audio-lines' },
		{ name: 'Speaches', icon: 'i-lucide-mic' },
		{ name: 'LocalAI', icon: 'i-lucide-cpu' },
		{ name: 'whisper.cpp server', icon: 'i-lucide-audio-waveform' },
		{ name: 'OpenAI and other OpenAI-compatible services', icon: 'i-simple-icons-openai' },
	] },
	{ title: 'Storage', items: [
		{ name: 'Local disk', icon: 'i-lucide-hard-drive' },
		{ name: 'Cloudflare R2', icon: 'i-simple-icons-cloudflare' },
		{ name: 'Amazon S3', icon: 'i-simple-icons-amazons3' },
		{ name: 'DigitalOcean Spaces', icon: 'i-simple-icons-digitalocean' },
		{ name: 'Any S3-compatible bucket', icon: 'i-lucide-database' },
	] },
	{ title: 'Sign-in', items: [
		{ name: 'OpenID Connect', icon: 'i-simple-icons-openid' },
		{ name: 'Pocket ID', icon: 'i-lucide-id-card' },
		{ name: 'Authentik', icon: 'i-simple-icons-authentik' },
		{ name: 'Authelia', icon: 'i-simple-icons-authelia' },
		{ name: 'Keycloak', icon: 'i-simple-icons-keycloak' },
		{ name: 'Cloudflare Access', icon: 'i-simple-icons-cloudflare' },
		{ name: 'Tailscale', icon: 'i-simple-icons-tailscale' },
		{ name: 'Passkeys', icon: 'i-lucide-key-round' },
		{ name: 'Two-factor codes', icon: 'i-lucide-smartphone' },
	] },
	{ title: 'Import from', items: [
		{ name: 'Zipline', icon: 'i-lucide-server' },
		{ name: 'XBackBone', icon: 'i-lucide-server' },
		{ name: 'A folder of files', icon: 'i-lucide-folder-open' },
	] },
]

const spec = [
	{ label: 'Runs as', value: 'One Docker container, amd64 or arm64' },
	{ label: 'Database', value: 'SQLite in the data volume. No separate database, cache, or queue.' },
	{ label: 'File storage', value: 'Local disk or an S3-compatible bucket' },
	{ label: 'Backups', value: 'Built-in backup and restore commands' },
	{ label: 'Accounts', value: 'Multiple users with admin and member roles, SSO with Pocket ID, Authentik, Authelia, or Keycloak, or proxy sign-in through Cloudflare Access or Tailscale' },
	{ label: 'API', value: 'Documented REST API with an OpenAPI spec' },
]

const compose = `services:
  avenvail:
    image: ghcr.io/avenvail/avenvail:latest
    restart: unless-stopped
    ports:
      - "8080:8080"
    volumes:
      - avenvail-data:/data
      - avenvail-backups:/backups
    env_file: .env

volumes:
  avenvail-data:
  avenvail-backups:`

const env = 'Avenvail__BaseUrl=https://files.example.com'
</script>
