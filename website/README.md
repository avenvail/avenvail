# Avenvail website

The project website at [avenvail.dev](https://avenvail.dev): one static page built with Nuxt UI, separate from the documentation in `docs-site/`.

## Run locally

From the repository root, `docker compose up website` and open http://localhost:3002. Or here:

```bash
pnpm install
pnpm dev
```

`pnpm generate` writes the static site to `.output/public`.

## Screenshots

Every picture of the app is a real screenshot, made by `pnpm screenshots`. It needs Docker. The script:

1. starts a throwaway Avenvail, Avenvail OCR and WebDAV server from `screenshots/compose.yaml` (pinned image versions),
2. downloads the demo photos listed in `screenshots/photos.json` and checks their checksums,
3. renders the synthetic receipts, screenshots, posters and PDFs in `screenshots/samples.mjs`,
4. creates the folders, fields, connections and workflows, uploads everything and waits for the workflow runs to finish,
5. saves light and dark screenshots to `public/screenshots/` as AVIF and WebP at 1x and 2x, plus `public/og.png`,
6. removes the containers. `--keep` leaves them running on http://localhost:8090 (user `maya`, password `website screenshots password`).

To update the screenshots for a new release, change the image tags in `screenshots/compose.yaml` and run the script again.

The normal run needs no AI provider. To also run the receipt workflow with a real AI connection, set `SHOTS_AI_CONNECTION` to a connection create request, for example `{"typeId":"…","presetId":"…","name":"AI","settings":{…}}`. Use a temporary key with a low spending limit. The key is only sent to the throwaway instance; nothing writes it to disk or into a screenshot.

## Demo assets

- Photos: public domain (CC0) images from Wikimedia Commons. `screenshots/photos.json` records each one's source page, author and license. They are downloaded when the script runs, not stored in the repository.
- Everything else (receipts, app screenshots, posters, labels, PDFs) is generated from HTML in `screenshots/samples.mjs`. Every business, name and number in them is invented.

## Deployment

avenvail.dev is a Cloudflare Worker that serves `.output/public` as static assets (`wrangler.jsonc`), set up like the docs Worker:

1. **Workers & Pages › Create › Import a repository**, choose `avenvail/avenvail`, then set:
   - Project name: `avenvail-website` (must match `name` in `wrangler.jsonc`)
   - Root directory: `website`
   - Build command: `pnpm install --frozen-lockfile && pnpm generate`
   - Deploy command: `pnpm run deploy`
   - Build variables: `NODE_VERSION` = `26`, `PNPM_VERSION` = `11.24.0`
   - Build watch paths: include `website/*`
2. In the Worker's **Settings › Domains & Routes**, add the custom domains `avenvail.dev` and `www.avenvail.dev`. If Cloudflare reports an existing record on the apex or `www`, delete only that A, AAAA or CNAME record. Leave the MX, SPF, DKIM and verification records for mail (Zoho) as they are.
3. Add a redirect rule (**Rules › Redirect Rules**) sending `www.avenvail.dev/*` to `https://avenvail.dev/${1}` with a 301. For avenvail.com, add it as a zone and create the same kind of rule to `https://avenvail.dev`.
