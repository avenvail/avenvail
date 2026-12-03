# ADR 0003: CSRF via Origin check and custom header

- **Status:** Accepted for 0.1. Single sign-on (ADR 0015) keeps it unchanged: the provider callback is a top-level GET.
- **Date:** 2026-11-27

## Context

The dashboard is a same-origin SPA calling Minimal APIs with an HttpOnly session cookie. Classic antiforgery tokens add a token-fetch round trip and per-form plumbing with little extra benefit for this shape.

## Decision

`CsrfOriginCheck` middleware rejects (403, `code: csrf_rejected`) every `POST`/`PUT`/`PATCH`/`DELETE` under `/api` that has no `Authorization: Bearer` header unless both of these hold:

1. `Origin`, or the origin of `Referer` when `Origin` is absent, equals the configured `Avenvail:BaseUrl` origin.
2. The request carries `X-Avenvail-Request: 1`. A cross-site HTML form cannot set custom headers, and cross-site `fetch` cannot set them without a CORS preflight, which Avenvail never approves.

The session cookie is `HttpOnly`, `SameSite=Lax`, and `Secure` whenever the base URL is https.

Bearer-token requests (ShareX, CLI) carry no ambient credentials, so they are exempt. Routes outside `/api` that accept POST (`/d/{token}`) are authorized by the unguessable capability in the URL, not by a cookie.

## Consequences

- The base URL must be configured correctly. A mismatch blocks browser writes with an explicit error instead of failing open.
- Login is also protected, which prevents login CSRF.
- Tests cover a wrong origin, a missing header and the accepted path.
