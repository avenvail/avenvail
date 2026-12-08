# ADR 0020: OAuth sign-in for AI assistants

- **Status:** Accepted
- **Date:** 2026-12-08

## Context

The MCP server (`/mcp`, off by default) accepted only assistant tokens pasted into a client. Claude Code, Cursor and VS Code can send a header, but claude.ai, Claude Desktop and ChatGPT connect only through MCP's OAuth authorization (revision 2026-07-28): protected resource metadata (RFC 9728), the authorization code flow with PKCE, resource indicators (RFC 8707), and client ID metadata documents, with dynamic registration (RFC 7591) as a fallback. Avenvail already had scoped assistant tokens with revocation checked on every request, owner checks and per-workflow opt-in tied to the token.

## Decision

- **OpenIddict 7 as the authorization server**, on the existing SQLite database (its four tables, Guid keys). Endpoints `/oauth/authorize`, `/oauth/token`, `/oauth/revoke`, `/oauth/register`, metadata at `/.well-known/oauth-authorization-server`, and protected resource metadata at `/.well-known/oauth-protected-resource` and `.../mcp`. The issuer is `Avenvail:BaseUrl`, never the request; transport checks are left to that URL. All of it answers 404 while the MCP server is off, like `/mcp`.
- **Every approval is a connected app: an assistant token row.** It has `OAuthClientId`, `OAuthAuthorizationId`, the ticked scopes and an unusable random secret hash. Access tokens carry the row's id, and `/mcp` authenticates them through OpenIddict validation and then the same row query as pasted tokens (kind, not revoked or expired, owner active). Scopes, the assistant origin on workflows, rate limits and revocation are therefore unchanged. The token endpoint exchanges codes and refresh tokens only while the row is active. Disconnecting revokes the row, the OpenIddict authorization and its tokens. Approving the same app again revokes its earlier row.
- **Tokens.** Authorization code with PKCE `S256` only (plain removed), public clients only, `resource` limited to `{BaseUrl}/mcp` and validated as the access token's audience. Access tokens last an hour, refresh tokens 30 days and rotate. Tokens are protected with ASP.NET Core data protection, whose keys already persist in `/data/keys`, so no signing keys are stored; the ephemeral keys OpenIddict requires sign nothing that's issued. `offline_access` is always granted so apps get refresh tokens, and isn't advertised to clients.
- **Clients.** An `https` client ID with a path is fetched as a client ID metadata document on each authorization request: public addresses only, no redirects, 5 seconds, 5 KB, `client_id` must equal the URL, `token_endpoint_auth_method` must be `none`. Registration accepts redirect addresses over `https`, `http` on loopback only, or an app's own scheme (not `javascript:`, `data:` and similar), and always registers a public client. Redirects match exactly, except that a loopback address may come back on any port (RFC 8252). Clients that were never approved are removed after an hour, and registration is refused while 100 wait. `/oauth/*` is rate limited per address.
- **Consent in the web app.** `/oauth/authorize` sends the browser to `/connect` with the request's parameters. The page (sign-in first, returning there afterwards) shows the app's name, where it comes from (the document's host, or the redirect's host with a warning for self-registered apps) and the scopes to tick. Approving calls `POST /api/v1/oauth/consent`, which needs a recent identity confirmation like creating a token and returns a ticket: data-protected, five minutes, bound to the user and their security stamp and to a hash of the request's parameters. The page then navigates to `/oauth/authorize` with the ticket, which the endpoint checks against the session's user before issuing the code. A navigation rather than a form post keeps `form-action 'self'` in the CSP and the confirmation cookie on `/api/v1`. Denying sends `access_denied` to the app.

## Consequences

- Hosted Claude and ChatGPT must be verified end to end against a real instance before the website or README name them.
- Self-registered apps can choose any display name; the consent page says so and shows the redirect host.
- OAuth endpoints are excluded from the API reference; the consent endpoints are session-only.
