# Avenvail website

The project website at [avenvail.dev](https://avenvail.dev): one static page built with Nuxt UI, separate from the documentation in `docs-site/`.

## Run locally

From the repository root, `docker compose -f compose.dev.yaml up website` and open http://localhost:3002. Or here:

```bash
pnpm install
pnpm dev
```

`pnpm generate` writes the static site to `.output/public`.

## Workflow templates

`/workflows` and `/workflows/<slug>` are built from `workflow-library/` at the repository root (loader in `workflows/library.ts`, tests with `pnpm test`). A template's page is published once it has a `page.md` and a verified example; `WORKFLOW_DRAFTS=1 pnpm generate` also builds the drafts, marked noindex, for a preview. `pnpm capture-example` records an example from a real run, and `pnpm workflow-shots` takes the canvas screenshots and social images from the demo build. See [Workflow library](https://docs.avenvail.dev/development/workflow-library) in the development docs.

## Screenshots

Every picture of the app is a real screenshot, made by `pnpm screenshots`. It needs Docker. The script:

1. starts a throwaway Avenvail, Avenvail OCR and WebDAV server from `screenshots/compose.yaml` (pinned image versions),
2. downloads the demo photos listed in `screenshots/photos.json` and checks their checksums (Wikimedia's caches can serve a photo's thumbnail in more than one rendering, so `sha256` can list each verified one),
3. renders the synthetic receipts, screenshots, posters and PDFs in `screenshots/samples.mjs`,
4. creates the folders, fields, connections and workflows, uploads everything and waits for the workflow runs to finish,
5. saves light and dark screenshots to `public/screenshots/` as AVIF and WebP at 1x and 2x, plus `public/og.png`,
6. removes the containers. `--keep` leaves them running on http://localhost:8090 (user `maya`, password `website screenshots password`).

To update the screenshots for a new release, change the image tags in `screenshots/compose.yaml` and run the script again. Then run `pnpm press-kit` to refresh the PNG copies and logos in `press-kit/` at the repository root.

The normal run needs no AI provider. To also run the receipt workflow with a real AI connection, set `SHOTS_AI_CONNECTION` to a connection create request, for example `{"typeId":"…","presetId":"…","name":"AI","settings":{…}}`. Use a temporary key with a low spending limit. The key is only sent to the throwaway instance; nothing writes it to disk or into a screenshot.

## Demo assets

- Photos: public domain (CC0) images from Wikimedia Commons. `screenshots/photos.json` records each one's source page, author and license. They are downloaded when the script runs, not stored in the repository.
- Everything else (receipts, app screenshots, posters, labels, PDFs) is generated from HTML in `screenshots/samples.mjs`. Every business, name and number in them is invented.

## Deployment

avenvail.dev is a Cloudflare Worker that serves `.output/public` as static assets (`wrangler.jsonc`, which also turns on Workers Logs), set up like the docs Worker:

1. **Workers & Pages › Create › Import a repository**, choose `avenvail/avenvail`, then set:
   - Project name: `avenvail-website` (must match `name` in `wrangler.jsonc`)
   - Root directory: `website`
   - Build command: `pnpm install --frozen-lockfile && pnpm generate`
   - Deploy command: `pnpm run deploy`
   - Build variables: `NODE_VERSION` = `26`, `PNPM_VERSION` = `12.29.0`
   - Build watch paths: include `website/*`, `workflow-library/*`, `docs-site/data/steps.json` and `scripts/umami.ts`
   - Production branch (**Settings › Build › Branch control**): `live`, which moves at each release (see [Sites in docs/releasing.md](../docs/releasing.md#sites)). Pushes to `main` build preview versions.
2. In the Worker's **Settings › Domains & Routes**, add the custom domain `avenvail.dev`. If Cloudflare reports an existing record on the apex, delete only that A, AAAA or CNAME record. Leave the MX, SPF, DKIM and verification records for mail (Zoho) as they are.
3. Redirect `www.avenvail.dev` to the apex. In DNS, add `AAAA www 100::`, proxied. Then add a redirect rule (**Rules › Redirect Rules**): custom filter `Hostname` equals `www.avenvail.dev`, dynamic target `concat("https://avenvail.dev", http.request.uri.path)`, status 301, **Preserve query string** on.
4. Redirect avenvail.com. Add it as a zone, add `A @ 192.0.2.1` and `AAAA www 100::` (both proxied), and create the same rule with `Hostname` is in `avenvail.com`, `www.avenvail.com`.

## Analytics

Page views are counted with [Umami](https://umami.is) when both build variables are set; without them the site ships no analytics script. Add them next to `NODE_VERSION` in the Worker's build settings:

- `UMAMI_SCRIPT_URL`: the tracker script, for example `https://cloud.umami.is/script.js` or `https://<your Umami>/script.js` (https only)
- `UMAMI_WEBSITE_ID`: the website ID from Umami's **Settings › Websites**

The script only counts visits on avenvail.dev (not previews or `localhost`) and skips browsers that send Do Not Track. The shared setup is in `scripts/umami.ts`; the privacy note is [avenvail.dev/privacy](https://avenvail.dev/privacy) (`website/app/pages/privacy.vue`). Update that page if what is collected changes.

## Search engines

`pnpm check` (after `pnpm generate`) checks the canonical URL, `robots.txt`, `sitemap.xml` and the `noindex` header that `public/_headers` sends on the Worker's `workers.dev` addresses. After a deploy, `node scripts/check-seo-deploy.mjs` from the repository root checks the live sites and the redirects above.
