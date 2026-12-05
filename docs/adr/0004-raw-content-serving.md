# ADR 0004: Serving untrusted bytes on the application origin

- **Status:** Accepted
- **Date:** 2026-11-27

## Context

Shares are served from the same origin as the authenticated dashboard in the default single-domain deployment. ShareX users need images to render inline, because that is what makes links useful in chat clients. Uploaded HTML, SVG or XML must never execute script on this origin.

## Decision

Every raw-byte response (`/s/{token}/raw`, `/api/v1/files/{id}/content`) sends:

- `Content-Security-Policy: sandbox`: an opaque origin with no scripts, forms or plugins, even if a browser does render the content.
- `X-Content-Type-Options: nosniff`.
- `Referrer-Policy: no-referrer`, and `Cross-Origin-Resource-Policy` set to `cross-origin` for public shares (so they embed elsewhere) and `same-origin` for private content.
- `X-Robots-Tag: noindex, nofollow`.
- `Cache-Control` with `no-transform`, so a compressing proxy (Caddy's `encode`) cannot change the bytes behind a strong ETag or a range.

Content types come from server-side magic-byte detection (`ContentTypes.Detect`); the client-declared type is ignored. Only an allowlist renders `inline`: PNG, JPEG, GIF, WebP, AVIF, MP4, WebM, common audio, and UTF-8 text served as `text/plain`. Everything else, and anything with an active extension (`.html`, `.svg`, `.xml`, …), is served as `application/octet-stream` with `Content-Disposition: attachment`.

PDF is excluded from inline rendering for now. Chromium's PDF viewer is known not to render inside sandboxed documents, and this has not been verified across browsers. Re-evaluate PDF with a browser test.

Range requests are implemented in Avenvail (single range, `If-Range`, 416) rather than relying on seekable streams, so the S3 provider uses the same code path through ranged GETs.

## Consequences

- A separate media origin remains optional defense in depth, not the primary control.
- Public raw responses use `Cache-Control: public, max-age=300, s-maxage=0, proxy-revalidate`, capped at the time left before the share expires. Browsers may reuse a copy for up to 5 minutes, but shared caches such as a CDN must revalidate every time, so revoking a link or adding a password to it takes effect at once, and an expiring one never outlives its expiry. Private content is `private, no-store`. Revoked, expired and deleted links return 404 with `no-store` for GET, HEAD, range and conditional requests alike.
- `?download=1` (or `true`) forces `attachment` on any type.
- A stored object that is missing returns 404 and logs an error, before any body or serving headers are sent.
- Every other response gets `frame-ancestors 'none'`, `X-Frame-Options: DENY`, `nosniff` and a referrer policy unless the route sets its own CSP (`SecurityHeaders`).
