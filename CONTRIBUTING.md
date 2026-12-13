# Contributing to Avenvail

Thanks for helping. Avenvail is a self-hosted file hosting, sharing and automation platform, built first for its maintainer's own use and then broadened for the self-hosting community. This guide says what's welcome, how to get set up, and what a pull request needs before it can be merged.

## Before you start

- **Bugs:** search the [issues](https://github.com/avenvail/avenvail/issues), then open a bug report with the version, steps to reproduce and what you expected.
- **Questions and ideas:** use [Discussions](https://github.com/avenvail/avenvail/discussions), not issues.
- **Security issues:** don't open an issue. Follow [`SECURITY.md`](SECURITY.md).
- **Looking for something to work on?** Issues labelled [`good first issue`](https://github.com/avenvail/avenvail/labels/good%20first%20issue) are small and well described. Say in the issue that you're taking it, so nobody else starts the same work.
- **Bug fixes, docs fixes and small improvements**, including small UI improvements, can go straight to a pull request.
- **Significant changes** start as an issue or discussion: new features, and changes to the API, the database schema or the plugin contracts. Wait for a maintainer to agree on the approach before you build it, so your work isn't turned down at review.

### Currently out of scope

These aren't on the roadmap right now. That's a matter of priorities, not a permanent no, and it may change as the project grows. If you want to work on one, start a discussion first.

- Open registration
- Themes
- PostgreSQL or MySQL as the database
- SFTP or SMB access

## Development setup

You need the .NET SDK 10.0.4xx, Node 26, pnpm 11 and Docker. Node 26 doesn't include Corepack, so install pnpm with `npm install -g pnpm@11.24.0`; the version is in `packageManager` in each `package.json`. Every command in this guide starts from the repository root. The development servers keep running, so start each in its own terminal:

```bash
# Terminal 1: API on :5080
cd backend/Avenvail.Api && dotnet run

# Terminal 2: dashboard on :3000, proxying the API
cd frontend && pnpm install && pnpm dev

# Terminal 3, if you're changing docs: documentation site on :3001
docker compose -f compose.dev.yaml up docs
```

On first run, complete setup with the secret in `.data/bootstrap-secret` at the repository root. To run the whole app as it ships, use `cp .env.example .env && docker compose -f compose.dev.yaml up --build`. The root `compose.yaml` is the install file and only pulls published images.

[Local development](https://docs.avenvail.dev/development) covers the rest: migrations, the generated API client, translations, the Content-Security-Policy and testing against S3.

### Repository layout

| Path | What it is |
| --- | --- |
| `backend/Avenvail.Api` | ASP.NET Core API, storage, auth, share pages |
| `backend/Avenvail.Plugins` | Contracts for plugins: jobs, events, file processors, workflow steps, connections |
| `backend/plugins/` | Plugins compiled into the server |
| `backend/Avenvail.Tests` | xUnit tests that run the real app on SQLite and local storage |
| `frontend/` | Nuxt dashboard (Nuxt UI), with Vitest and Playwright tests |
| `docs-site/` | User documentation at [docs.avenvail.dev](https://docs.avenvail.dev) |
| `website/` | Project website at [avenvail.dev](https://avenvail.dev) |
| `docs/` | Architecture decision records, workflow engine design, release process |

## Making a change

### Tests

Changes to behavior come with tests: a bug fix gets a test that fails without it, and a feature gets tests for what it does. Typo fixes, dependency updates and other changes that don't alter behavior don't need new tests. Prefer unit tests, and add an end-to-end test only for what a unit test can't reach.

```bash
dotnet test Avenvail.slnx                     # backend
(cd frontend && pnpm test)                    # dashboard unit tests (Vitest)
(cd frontend && pnpm e2e)                     # end-to-end (Playwright)
```

The end-to-end tests run against a running server at `AVENVAIL_E2E_URL` (default `http://localhost:8080`), set up with the bootstrap secret in `AVENVAIL_E2E_SECRET`. Start the server with `Avenvail__Live__ConnectsPerMinute=1000`, `Avenvail__SignInsPerMinute=1000` and `Avenvail__Outbound__AllowedHosts__0=localhost`, as CI does (some tests start fake AI and speech-to-text services, which the server reaches at `AVENVAIL_E2E_FAKES_HOST`, default `localhost`); see the `e2e` job in `.github/workflows/ci.yml` for the full set of options.

### Checks

Run the ones for the parts you changed before you push. CI runs the same ones.

```bash
dotnet format Avenvail.slnx --verify-no-changes                  # backend
(cd frontend && pnpm lint && pnpm typecheck && pnpm generate)    # dashboard
(cd docs-site && pnpm lint && pnpm generate && pnpm check)       # docs site
```

`pnpm lint:fix` fixes formatting in the dashboard and docs site: tabs, single quotes, no semicolons.

### Code

- **Reuse before you add.** Look for an existing composable or component first, such as `useCursorList`, `useSharedCache`, `useErrorToast`, `useConnectionForm` or `AppConfirmDialog`. When two places need the same logic, extract it into a composable rather than copying it.
- **Call the API through the generated client** (`import * as Api from '~/api/generated'`). Hand-written `$fetch` and `useFetch` calls fail lint. After changing an endpoint, rebuild the backend, run `pnpm api:types` and commit the regenerated files.
- **Put every dashboard string in `frontend/i18n/locales/en.json`** and use it by key. Don't hardcode text in components.
- **Use `AppIconButton` for buttons that show only an icon.** It adds the tooltip and the accessible name from one `label`; lint fails on a bare icon-only `UButton`. Pick icons from the table in the [development docs](https://docs.avenvail.dev/development#icon-buttons) so the same action looks the same everywhere.
- **Use Nuxt UI components and semantic color tokens** (`text-muted`, `bg-elevated`, `primary`) rather than hardcoded colors. The dashboard aims to feel like a restrained native file explorer, so keep decoration to a minimum.
- **Keep comments rare.** Comment only where the reason for the code isn't clear from the code.
- **Pin dependencies** to exact versions, and pin GitHub Actions to a full commit SHA.
- **Schema changes** need an EF Core migration in `backend/Avenvail.Api/Data/Migrations`.

### Plugins

New workflow steps, jobs, file processors and connection types go in a plugin under `backend/plugins/`, referencing only `Avenvail.Plugins`. [Plugin development](https://docs.avenvail.dev/development/plugins) starts with a walkthrough that builds a first step, and says how a plugin reaches users. Plugins are compiled into the server and run with its full trust. A new plugin is a significant change, so start with a discussion.

### Translations

Translations are done on [Hosted Weblate](https://hosted.weblate.org/projects/avenvail/), so you don't need Git or a development setup. Sign in, pick a language (or start a new one) and translate in the browser. There are two components: **Dashboard** (the web app) and **Share pages** (what people see when they open a shared link).

- Keep placeholders such as `{name}` and `{count}` exactly as they are. Strings with `|` are plurals: write one form for each [plural category](https://www.unicode.org/cldr/charts/latest/supplemental/language_plural_rules.html) your language uses for whole numbers, in the order zero, one, two, few, many, other, separated by `|` (German: `1 Datei | {count} Dateien`). If the English starts with a form for none (`No files | …`), start with one too. The CI check names the forms a string needs.
- Weblate opens a pull request with your work. CI checks that keys, placeholders and plural forms match English, and translations that pass are merged. Reviews from other speakers of your language are welcome: use Weblate's suggestions and votes.
- If an English string is unclear or hard to translate, comment on it in Weblate, or open an issue.
- Merged translations ship in the next release. To try one sooner, run the dashboard from source and pick the language from the user menu.

You can also help when you change the dashboard: write whole sentences with placeholders (`{name}`) rather than joining fragments, use the plural form (`No files | {n} file | {n} files`) for counts, write `…` rather than three dots, and give each string its own key even when the English happens to match another. Don't edit translation files other than `en.json` by hand; Weblate owns them.

How languages are wired up is in [Local development](https://docs.avenvail.dev/development#translations).

### Documentation

A change that users or self-hosters would notice isn't done until its docs are. Add or update the pages in `docs-site/content/` for anything a user or self-hoster would notice, following [Writing documentation](https://docs.avenvail.dev/development/documentation). When a change adds a workflow step, update `docs-site/data/steps.json` as that page describes.

If your change closes a gap with another tool, update the [comparisons](https://docs.avenvail.dev/comparisons) in `docs-site/content/99.comparisons/` in the same pull request: the matrix, the gap lists and that tool's page.

## Pull requests

- Open your pull request as a **draft** while you're working. Drafts don't run CI. Mark it ready for review when it's done and the checks pass locally.
- On your first pull request, GitHub waits for a maintainer to approve CI before it runs. After that it runs by itself.
- Your branch must be up to date with `main` before it's merged. If GitHub says it's out of date, use **Update branch** or merge `main` into it.
- Keep each pull request to one change. Split unrelated fixes into their own.
- **Title:** an imperative sentence in sentence case that says what the change does for someone using Avenvail, such as "Add a total size limit to upload requests". No `feat:` or `fix:` prefixes. Pull requests are squash-merged, so the title becomes the commit on `main`.
- **Description:** what changed and why, how you tested it, and screenshots in light and dark mode for anything visible. Link the issue it closes.
- A pull request is merged when **CI passed** is green and a maintainer has reviewed it.

### AI-assisted contributions

You may use AI tools; the maintainer does too. You're responsible for everything you submit: you must understand every line, have run it, and be able to answer questions about it in review. Say in the description if an AI tool wrote a substantial part of the change. Issues and pull requests that look generated and unreviewed are closed without a detailed review.

## Licensing

Avenvail is released under the [GNU Affero General Public License v3.0 or later](LICENSE) (`AGPL-3.0-or-later`). Contributions come in under the same license they go out under: by opening a pull request, you agree that your contribution is licensed under `AGPL-3.0-or-later`. There's no contributor license agreement or sign-off to add. Only add code or dependencies whose licenses are compatible with the AGPL.

## Code of conduct

Everyone taking part is expected to follow the [Code of Conduct](CODE_OF_CONDUCT.md).
