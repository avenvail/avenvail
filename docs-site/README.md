# Tessra docs

The user documentation site, built with Nuxt UI and Nuxt Content and generated as static files. Pages are Markdown in `content/`.

## Run locally

From the repository root, `docker compose up docs` and open http://localhost:3001. Or here:

```bash
pnpm install
pnpm dev
```

`pnpm generate` writes the static site to `.output/public`.

## Deployment

docs.tessra.dev is a Cloudflare Worker that serves `.output/public` as static assets (`wrangler.jsonc`). Cloudflare builds and deploys it on every push to `main`.

One-time setup in the Cloudflare dashboard:

1. Add `tessra.dev` as a domain and point its nameservers at Cloudflare.
2. **Workers & Pages › Create › Import a repository**, choose `BrOstro/tessra`, then set:
   - Project name: `tessra-docs` (must match `name` in `wrangler.jsonc`)
   - Root directory: `docs-site`
   - Build command: `pnpm install --frozen-lockfile && pnpm generate`
   - Deploy command: `pnpm run deploy`
   - Build variables: `NODE_VERSION` = `26`, `PNPM_VERSION` = `11.24.0`
   - Build watch paths: include `docs-site/*`, so app-only changes don't redeploy the docs
3. In the Worker's **Settings › Domains & Routes**, add the custom domain `docs.tessra.dev`.

Preview builds of other branches are optional; turn them off under **Settings › Build** if you don't want them.
