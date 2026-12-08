# ADR 0019: Proxy sign-in with a trusted header

- **Status:** Accepted
- **Date:** 2026-12-08

## Context

Many self-hosters put Authelia, Authentik's proxy outpost, oauth2-proxy, Cloudflare Access or Tailscale Serve in front of every app and expect the app to accept the user the proxy signed in, passed in a header. Avenvail already had passwords, OIDC single sign-on (ADR 0015), two-factor and passkeys (ADR 0016) and scoped API tokens. A header is only as trustworthy as the connection it arrives on, so the risk is anyone reaching Avenvail directly, or through a proxy that passes a visitor's own header on.

## Decision

- **Off by default, configured in the environment.** `Avenvail:TrustedHeader:*`: `Enabled`, `TrustedProxies`, `UserHeader` (`Remote-User`), `GroupsHeader` (`Remote-Groups`), `AutoCreateUsers`, `AllowedGroups`, `AdminGroups`, `LogoutUrl`, `DisablePasswordLogin`. Startup fails when it's enabled without trusted proxies, with an entry that isn't an address or CIDR range, or with a range that covers every address.
- **Trust the connection, not forwarded headers.** A startup filter registered ahead of the host's own records the TCP peer address before `ASPNETCORE_FORWARDEDHEADERS_ENABLED` can rewrite it from `X-Forwarded-For`. Only that address is compared with `TrustedProxies`. IPv4-mapped IPv6 addresses count as IPv4.
- **The header starts an ordinary session.** Middleware after authentication looks at `/api` requests without a bearer token (webhooks excluded). A header from an untrusted address is ignored and logged at most once a minute. A trusted header that names the current session's user changes nothing; one naming someone else starts a session for them with authentication method `proxy`; one naming someone who may not sign in (unknown without auto-create, outside the allowed groups, disabled, locked out, empty, sent twice or containing a comma) ends any session. Requests without the header keep their session, so paths the proxy leaves public still work. Reusing the session cookie keeps the CSRF origin check (which runs before authentication on every unsafe cookie request), session validation, identity confirmation and live updates unchanged.
- **Matched by user name.** The header value is matched to Avenvail user names ignoring case. Unlike OIDC there is no stable subject to link, and the proxy is trusted by configuration. `admin rename-user` gives existing accounts the name the proxy sends, such as an email address. Auto-created accounts take the header value as their name and are refused if it isn't a valid user name.
- **Groups.** `AllowedGroups` is checked on every request. `AdminGroups`, when set, decides the role at each sign-in (Admin when in one of the groups, Member otherwise), except that the last active administrator is never demoted. Role changes are audited with `via: proxy`. This is the one place a role comes from outside Avenvail; OIDC still leaves roles to Avenvail.
- **Sign out and confirmation.** Sign out returns `LogoutUrl` so the app can leave through the proxy's logout, since the proxy would otherwise sign the person straight back in. A proxy sign-in counts as a recent confirmation like any sign-in; afterwards a request that comes through the proxy as the same user can confirm identity (`POST /api/v1/account/confirm-identity/proxy`), the same strength as confirming with single sign-on. Proxy sign-ins skip Avenvail's two-factor codes.
- **Visible, read-only.** `GET /api/v1/auth/trusted-header/configuration` (admin) returns the settings plus whether this request came from a trusted proxy, the header user and the peer address, shown on Settings › Authentication. The sign-in page shows why the header didn't sign the request in (`proxyError` in the sign-in options).

## Consequences

- No schema change.
- Tests drive the middleware through the real app with a test-only startup filter that sets the peer address, including a forwarded-headers spoof that fails without the peer filter.
- Cloudflare Access's signed token isn't verified, so the docs only recommend Access behind a Cloudflare Tunnel. Verifying `Cf-Access-Jwt-Assertion` could be added later.
- Proxies must strip visitor-supplied copies of the header. The docs show how for Caddy (inside `route`, and 2.11.2+ for CVE-2026-30851), Traefik and the others.
