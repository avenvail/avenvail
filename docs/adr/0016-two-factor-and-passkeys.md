# ADR 0016: Two-factor codes and passkeys

- **Status:** Accepted
- **Date:** 2026-12-03

## Context

After single sign-on ([ADR 0015](0015-single-sign-on.md)), the second half of the sign-in work is stronger local sign-in: authenticator-app codes and passkeys. ASP.NET Core Identity in .NET 10 implements both, including WebAuthn attestation and assertion, so no third-party security library is needed.

## Decision

- **Authenticator codes (TOTP) as a second step after a password.** Identity's authenticator token provider (SHA-1, 6 digits, 30 seconds, what every app supports). `PasswordSignInAsync` returns "requires two-factor" and Identity's two-factor cookie (`avenvail_2fa`, 5 minutes, SameSite Strict) carries the user to `/api/v1/auth/login/two-factor`. Wrong codes count toward the same lockout as wrong passwords; both steps are rate limited.
- **Setup is confirmed before it counts.** `setup` stores a new secret without touching the security stamp (so the session survives); `enable` requires a valid code, turns two-factor on, issues 10 recovery codes once and refreshes the session cookie. Turning it off or replacing recovery codes needs a recent identity confirmation (see the addenda), so a stolen session alone can't remove the factor.
- **Recovery codes** are Identity's (stored hashed in `UserTokens`), accepted with or without the dash and in any case.
- **Passkeys are a sign-in of their own**, not a second factor: user verification is required, so a passkey already covers possession and the person. Credentials are discoverable (usernameless sign-in). Relying party id is the host of `Avenvail:BaseUrl`; origins other than the base URL's origin are refused. The challenge state lives in Identity's two-factor cookie between options and response.
- **Schema.** Passkeys use Identity's `IdentityUserPasskey<Guid>` in a new `UserPasskeys` table. It is configured explicitly in `AvenvailDbContext` instead of through Identity's schema version 3 option, because that option is read from the app's services and contexts built without them (design time, backups) must produce the same model.
- **What skips two-factor.** Passkey and single sign-on sessions don't ask for codes (the provider owns its factors). Two-factor only shows for accounts with a usable password. API tokens are unaffected.
- **Recovery.** An admin's reset removes password, single sign-on link, two-factor and passkeys. The `admin reset-password` command sets a new password and removes the same things, so losing a phone never needs database surgery.

## Consequences

- One migration (`AddPasskeys`), additive.
- Backend tests compute real TOTP codes; the WebAuthn path is covered end to end in Playwright with Chromium's virtual authenticator.
- Passkeys are bound to the domain; moving `Avenvail:BaseUrl` to another domain means adding them again.

## Addendum: confirming identity before adding a sign-in method (December 2026)

A stolen session cookie alone could add a passkey, turn on two-factor with an attacker's authenticator, set a first password on an SSO-only account or link another SSO identity, and keep access after a password change. These now need a recent confirmation: a short-lived `avenvail_confirmed` cookie (10 minutes, HttpOnly, SameSite=Strict, path `/api/v1`), protected with Data Protection and bound to the user id and security stamp. Every session sign-in sets it (cookie `OnSigningIn`), so a fresh sign-in needs no extra step. Otherwise `POST /api/v1/account/confirm-identity` takes the password (plus a code when two-factor is on), `/confirm-identity/passkey` takes a passkey assertion for the same user, and `sso/start?intent=confirm` takes the linked SSO identity. Gated endpoints answer 403 `identity_confirmation_required` with the methods the user has, and the settings page opens a dialog and retries. The confirmation endpoints aren't rate limited per IP; the account lockout limits guessing, and they only accept the signed-in user's own credentials.

## Addendum: changing or removing a sign-in method, and lockout (December 2026)

- **Changing or removing a sign-in method needs a recent confirmation, like adding one**: changing the password while two-factor is on, turning two-factor off, replacing recovery codes, removing a passkey and unlinking single sign-on. The confirmation is the only proof they ask for: a separate code on top would take two recovery codes from someone without their authenticator. Changing a token's intake workflow needs one too, since it can skip processing. Without two-factor the current password is the same proof the confirmation asks for, so changing it doesn't ask twice; wrong guesses count toward the lockout. Revoking tokens and connected apps stays open to any session, because it only takes access away. Renaming a passkey does too, because it changes no access.
- **The lockout only guards the password and codes.** Passkey, single sign-on and proxy sign-in don't check it, since nothing about them can be guessed, and otherwise anyone who knows a user name could keep that person out. Accounts without a password don't count failures at all.
- **Password sign-in gives one answer for every failure**: `invalid_credentials` for an unknown, passwordless, disabled or locked account too, after the same hashing work, so it doesn't tell which user names exist.
