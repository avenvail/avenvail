# ADR 0001: Nuxt SPA dashboard served by ASP.NET Core; docs as a separate site

- **Status:** Accepted (validated by the 0.0 spike)
- **Date:** 2026-11-27

## Context

The original plan put the dashboard and the Nuxt Content documentation into one static build served by ASP.NET Core. That made Nuxt Content's runtime query, navigation and search behavior part of the application's critical path and the main risk of the architecture spike. It also tied docs releases to app releases and made the image larger.

## Decision

- The dashboard is a client-rendered Nuxt SPA (`ssr: false`). `nuxt generate` writes static files to `.output/public`, which the Dockerfile copies into the API's `wwwroot`. The runtime image contains no Node process.
- ASP.NET Core serves the SPA and the API on one origin. `MapFallbackToFile("index.html")` handles deep links. Explicit 404 fallbacks for `/api/**`, `/s/**`, `/d/**` and `/health/**` ensure the SPA never shadows server routes.
- Public share pages (`/s/{token}`) and deletion pages (`/d/{token}`) are rendered by ASP.NET Core, so link-preview crawlers get OpenGraph tags without running JavaScript.
- Documentation will be a separate Nuxt Content static site (`docs-site/`, published at docs.avenvail.dev). It is not part of the application image.
- In development, Nitro `devProxy` forwards `/api`, `/s/`, `/d/` and `/health` from `localhost:3000` to the API. Browser, cookie and CSRF-origin behavior therefore match production.

## Consequences

- Spike evidence: deep links serve `index.html`; unknown `/api`, `/s` and `/health` paths return Problem Details 404s (integration tests). The dev proxy was verified end to end with cookie login and a bearer upload.
- Hashed `/_nuxt/*` assets get `immutable` caching. `index.html` is not cached long-term.
- If a future feature needs SSR, that is a new ADR, not a silent change.
