# ADR 0016: Two-factor codes and passkeys

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

After single sign-on ([ADR 0015](0015-single-sign-on.md)), the second half of the sign-in work is stronger local sign-in: authenticator-app codes and passkeys. ASP.NET Core Identity in .NET 10 implements both, including WebAuthn attestation and assertion, so no third-party security library is needed.

## Decision

- **Authenticator codes (TOTP) as a second step after a password.** Identity's authenticator token provider (SHA-1, 6 digits, 30 seconds, what every app supports). `PasswordSignInAsync` returns "requires two-factor" and Identity's two-factor cookie (`avenvail_2fa`, 5 minutes, SameSite Strict) carries the user to `/api/v1/auth/login/two-factor`. Wrong codes count toward the same lockout as wrong passwords; both steps are rate limited.
- **Setup is confirmed before it counts.** `setup` stores a new secret without touching the security stamp (so the session survives); `enable` requires a valid code, turns two-factor on, issues 10 recovery codes once and refreshes the session cookie. Turning it off or replacing recovery codes needs a current app code or a recovery code, so a stolen session alone can't remove the factor.
- **Recovery codes** are Identity's (stored hashed in `UserTokens`), accepted with or without the dash and in any case.
- **Passkeys are a sign-in of their own**, not a second factor: user verification is required, so a passkey already covers possession and the person. Credentials are discoverable (usernameless sign-in). Relying party id is the host of `Avenvail:BaseUrl`; origins other than the base URL's origin are refused. The challenge state lives in Identity's two-factor cookie between options and response.
- **Schema.** Passkeys use Identity's `IdentityUserPasskey<Guid>` in a new `UserPasskeys` table. It is configured explicitly in `AvenvailDbContext` instead of through Identity's schema version 3 option, because that option is read from the app's services and contexts built without them (design time, backups) must produce the same model.
- **What skips two-factor.** Passkey and single sign-on sessions don't ask for codes (the provider owns its factors). Two-factor only shows for accounts with a usable password. API tokens are unaffected.
- **Recovery.** An admin's reset removes password, single sign-on link, two-factor and passkeys. The `admin reset-password` command also turns two-factor off, so losing a phone never needs database surgery.

## Consequences

- One migration (`AddPasskeys`), additive.
- Backend tests compute real TOTP codes; the WebAuthn path is covered end to end in Playwright with Chromium's virtual authenticator.
- Passkeys are bound to the domain; moving `Avenvail:BaseUrl` to another domain means adding them again.
