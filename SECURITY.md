# Security policy

## Reporting a vulnerability

Please report vulnerabilities privately, not in a public issue, a discussion or a pull request. Use either:

- [GitHub's private vulnerability reporting](https://github.com/avenvail/avenvail/security/advisories/new), or
- email to security@avenvail.dev.

Include the version (shown under **Settings › About**), steps to reproduce, and the impact you expect. A proof of concept helps, but please test only against an instance you run yourself.

## What happens next

Avenvail is maintained by one person, in their own time. You'll get a first reply within a week saying whether the report is confirmed. Fixes are developed privately and released as soon as they're ready, then published as a GitHub security advisory that credits you, unless you'd rather not be named. Please keep the details private until the fix is released.

## Supported versions

Security fixes go into the next release. Only the latest release is supported, so the fix for a problem in an older version is to upgrade.

## Scope

In scope: the Avenvail server, dashboard, share pages, the OCR worker, the published Docker images, and the release process.

Not a vulnerability on its own:

- Something only an administrator can do, since administrators control the instance.
- Plugins you add yourself, which run with the server's full trust.
- Missing hardening with no attack that uses it. These are welcome as ordinary issues.
