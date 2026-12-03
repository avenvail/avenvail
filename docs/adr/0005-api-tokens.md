# ADR 0005: API token format and storage

- **Status:** Accepted for 0.1
- **Date:** 2026-11-27

## Context

ShareX, curl and scripts authenticate with bearer tokens. The spike used one token from the environment. 0.1 needs tokens the owner issues, scopes independently, revokes immediately, and that never sit in the database in usable form.

## Decision

- **Format:** `avn_` followed by 43 base64url characters (256 random bits). The prefix lets secret scanners and people recognize a leaked Avenvail token.
- **Identifier:** the first 12 characters (`avn_` plus 8) are stored in clear and shown in lists so the owner can tell tokens apart. They reveal 48 of the 256 bits.
- **Storage:** only SHA-256 of the whole token. Unsalted SHA-256 is appropriate because the input is high-entropy random data; passwords use Identity's hasher instead. The secret is returned once, by the create call.
- **Validation:** every request hashes the presented token and looks it up, rejecting revoked and expired tokens. No cache, so revocation applies to the next request. `LastUsedAt` is written at most once a minute per token.
- **Scopes:** `upload:create`, `files:read`, `files:write`, `shares:create`, granted independently and stored space-separated. A browser session carries all of them. An upload gets a public share link only when its token has `shares:create`.
- **Management:** `/api/v1/tokens` accepts browser sessions only, so a token can never mint or revoke tokens.
- **Lockout:** password lockout does not disable tokens, so repeated failed sign-ins cannot stop an owner's uploads.

## Consequences

Each token request costs one indexed SQLite read. A stolen database leaks token identifiers, names and scopes but no usable secrets. Lost tokens cannot be recovered, only replaced.
