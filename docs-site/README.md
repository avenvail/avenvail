# Avenvail docs

The user documentation site, built with Nuxt UI and Nuxt Content and generated as static files. Pages are Markdown in `content/`.

## Run locally

From the repository root, `docker compose -f compose.dev.yaml up docs` and open http://localhost:3001. Or here:

```bash
pnpm install
pnpm dev
```

`pnpm generate` writes the static site to `.output/public`, and `pnpm check` then checks every internal link and `#anchor` in it, and fails on pages that render a broken title, description or value such as `[object Object]`. It also fails when a link to another site doesn't open in a new tab. CI runs both.

## Moving a page

Folders and numeric prefixes in `content/` set the sidebar order; URLs drop the prefixes. A `section:` in a page's frontmatter groups consecutive pages under that heading in the sidebar without changing their URLs. When a page moves, add its old URL to `redirects.ts`. The build turns each entry into a `_redirects` rule for Cloudflare and a fallback page at the old address, and `pnpm check` fails if a page still links to an old URL. Update links to the page from the app too (`docs(...)` and `AppDocsLink` in `frontend/`, `DocsPath` in connection presets).

Write links to other sites as plain Markdown. The build opens them in a new tab with `rel="noopener noreferrer"`; links within the docs stay in the same tab. Components that link out need `target="_blank"` themselves.

## Deployment

docs.avenvail.dev is a Cloudflare Worker that serves `.output/public` as static assets (`wrangler.jsonc`). Cloudflare deploys it from the `live` branch, which moves at each release (see [Sites in docs/releasing.md](../docs/releasing.md#sites)); pushes to `main` build preview versions. `wrangler.jsonc` also turns on Workers Logs (`observability.logs`), so a deploy keeps the logging set in the dashboard.

One-time setup in the Cloudflare dashboard:

1. Add `avenvail.dev` as a domain and point its nameservers at Cloudflare.
2. **Workers & Pages › Create › Import a repository**, choose `avenvail/avenvail`, then set:
   - Project name: `avenvail-docs` (must match `name` in `wrangler.jsonc`)
   - Root directory: `docs-site`
   - Build command: `pnpm install --frozen-lockfile && pnpm generate`
   - Deploy command: `pnpm run deploy`
   - Build variables: `NODE_VERSION` = `26`, `PNPM_VERSION` = `12.29.0`
   - Build watch paths: include `docs-site/*` and `scripts/umami.ts`, so app-only changes don't redeploy the docs
   - Production branch (**Settings › Build › Branch control**): `live`
3. In the Worker's **Settings › Domains & Routes**, add the custom domain `docs.avenvail.dev`.

`public/_headers` sends `X-Robots-Tag: noindex` on the Worker's `workers.dev` addresses, so only docs.avenvail.dev is indexed.

Keep preview builds on: they are how changes on `main` can be checked before a release.

## Analytics

Page views are counted with [Umami](https://umami.is) when both build variables are set; without them the site ships no analytics script. Add them next to `NODE_VERSION` in the Worker's build settings:

- `UMAMI_SCRIPT_URL`: the tracker script, for example `https://cloud.umami.is/script.js` or `https://<your Umami>/script.js` (https only)
- `UMAMI_WEBSITE_ID`: the website ID from Umami's **Settings › Websites**

The script only counts visits on docs.avenvail.dev (not previews or `localhost`) and skips browsers that send Do Not Track. The shared setup is in `scripts/umami.ts`; the privacy note is [avenvail.dev/privacy](https://avenvail.dev/privacy) (`website/app/pages/privacy.vue`). Update that page if what is collected changes.
