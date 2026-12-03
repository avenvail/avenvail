# ADR 0015: Single sign-on with one OpenID Connect provider

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

Self-hosters often run an identity provider (Pocket ID, Authentik, Authelia, Keycloak) and expect apps to sign in through it. Avenvail had local passwords only, on ASP.NET Core Identity with a session cookie, plus scoped API bearer tokens for ShareX and scripts. Two-factor authentication and passkeys follow in a separate change.

## Decision

- **One provider, configured in the environment.** `Avenvail:Oidc:*` settings (authority, client id, secret or secret file, display name, scopes). No admin UI: a provider is part of the deployment, like storage, and configuration is validated at startup. Multiple providers can be added later by keying settings by name.
- **Standard handler, safest flow.** `Microsoft.AspNetCore.Authentication.OpenIdConnect` with the authorization code flow, PKCE, nonce and state, `response_mode=query` so the callback is a top-level GET (Lax cookies, CSRF origin check unaffected), raw claim names, and userinfo claims (some providers send groups only there). The redirect URI is built from `Avenvail:BaseUrl`, never the Host header. The provider's result goes into a short-lived external cookie; `/api/v1/auth/sso/complete` turns it into a normal Avenvail session with authentication method `sso`.
- **Accounts are linked by issuer and subject.** Stored in Identity's existing `UserLogins` table (`LoginProvider` = issuer, `ProviderKey` = `sub`), so no migration. Email and user names are never used to match, which prevents account takeover through an editable profile field. One link per account; linking again replaces it. One identity can be linked to one account.
- **How an identity gets an account.** By default an unknown identity is refused. A signed-in user links from Settings, or an administrator's setup link is finished with single sign-on (the token travels in a short-lived, data-protected HttpOnly cookie, never a URL). `AutoCreateUsers` creates Members on first sign-in. Roles stay in Avenvail. Brendan chose this default on 2026-12-03.
- **Allowed groups gate every single sign-on**, not just account creation, so removing someone from the group at the provider stops their single sign-on.
- **Passwords stay unless turned off.** `DisablePasswordLogin` refuses password sign-in, password changes and password setup links. Recovery is removing the setting and restarting; the admin CLI still resets passwords. Unlinking needs a password so nobody locks themselves out, and an account created by single sign-on can set a first password. Resetting a password from Settings › Users also removes the link, so the setup link really is the only way back in.
- **API tokens are unchanged.** Bearer tokens never go through the cookie or OIDC schemes and keep working across linking and unlinking.

## Consequences

- No schema change; linking data rides on Identity's tables and survives backups like the rest of the database.
- Tests run the real handler against an in-memory provider (discovery, keys, PKCE-checking token endpoint, userinfo) on the backchannel.
- Two-factor authentication and passkeys will skip sessions whose authentication method is `sso`, since the provider is responsible for its own factors.
