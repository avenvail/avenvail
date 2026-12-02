# Tessra

> Your files. Your infrastructure. Your workflows.

Tessra is an open-source, self-hosted file hosting, sharing and automation platform. ShareX is its first-class client. **Status: working toward 0.1. Not for real use yet.** See [`PROJECT.md`](PROJECT.md) for the specification and [`docs/spike-0.0.md`](docs/spike-0.0.md) for what the spike proved.

## Layout

```text
backend/Tessra.Api     ASP.NET Core (.NET 10) API, storage, auth, share pages
backend/Tessra.Plugins Contracts for plugins: jobs, events, file processors
backend/plugins/       Plugins compiled into the server (image thumbnails)
backend/Tessra.Tests   xUnit integration tests (real SQLite + local storage)
frontend/              Nuxt 4 SPA dashboard (Nuxt UI)
deployments/           ShareX template, dev S3 config, DigitalOcean installer
docs-site/             User documentation site (Nuxt Content)
docs/adr/              Architecture decision records
```

To add background jobs or file processors, see [Writing a plugin](docs/plugins.md).

The user documentation (starting with Automations) is a separate static site in `docs-site/`. Run it with `docker compose up docs` and open http://localhost:3001, or `pnpm install && pnpm dev` inside `docs-site/`.

## Run it (Docker)

```bash
cp .env.example .env      # set Tessra__BaseUrl
docker compose up --build
```

On first start Tessra has no account. It writes a one-time setup secret to `/data/bootstrap-secret`. Read it with `docker compose exec tessra cat /data/bootstrap-secret`, open http://localhost:8080 and create the administrator.

For a real installation (published image, HTTPS, configuration, backups, upgrades), see the **[documentation](https://docs.tessra.dev/getting-started/installation)**.

### API tokens

ShareX, curl and scripts use API tokens. Each token is shown once, stored only as a hash, and limited to the scopes you grant: `upload:create`, `files:read`, `files:write`, `shares:create`. Uploads get a public share link only when the token has `shares:create`. Revoking a token takes effect on its next request.

Create and revoke tokens under **Settings › API tokens**. The last step of first-run setup also offers to create a ShareX token. The API is `GET`/`POST /api/v1/tokens` and `DELETE /api/v1/tokens/{id}`, and only a signed-in browser session can use it, never a token.

### ShareX

1. In **Settings › API tokens**, create a token (the defaults are right for ShareX) and click **Download ShareX config**. The file already has your base URL and the token. To build one by hand instead, start from `deployments/sharex/tessra.sxcu`.
2. Double-click the file to import it into ShareX. Under Destinations, set the image, text and file uploaders to the custom ones and select "Tessra" in Custom uploader settings. Make sure After capture tasks includes "Upload image to host".
3. Capture something. The clipboard gets the raw link. ShareX's history keeps the deletion link, which opens a confirmation page.

Treat the `.sxcu` as a secret: it contains your token.

Upload with curl:

```bash
curl -H "Authorization: Bearer $TOKEN" -F "file=@screenshot.png" http://localhost:8080/api/v1/uploads
```

### Files and shares API

With a token (or the signed-in dashboard):

| Request | Scope | Does |
| --- | --- | --- |
| `GET /api/v1/files`, `GET /api/v1/files/{id}` | `files:read` | List files, or one file with its revision and shares |
| `PATCH /api/v1/files/{id}` with `{"name", "revision"}` | `files:write` | Rename. A stale `revision` gets `409`. Share links don't change |
| `DELETE /api/v1/files/{id}` | `files:write` | Delete the file and revoke its links |
| `GET /api/v1/files/{id}/shares` | `files:read` | List the file's share links |
| `POST /api/v1/files/{id}/shares` with optional `{"expiresAt"}` | `shares:create` | Create another share link |
| `DELETE /api/v1/shares/{id}` | `shares:create` | Revoke a share link |

If Tessra stops mid-upload, the partial upload is cleaned up on a later run (every 15 minutes by default) once it is older than `Tessra__Cleanup__PendingUploadGrace` (default `1.00:00:00`, one day). See `docs/adr/0007-upload-reservation-and-reconciliation.md`.

## Deploy on DigitalOcean

[`deployments/digitalocean/tessra-droplet.sh`](deployments/digitalocean/tessra-droplet.sh) sets up a Droplet with Tessra, Caddy (automatic HTTPS) and daily backups. See [DigitalOcean](https://docs.tessra.dev/self-hosting/digitalocean). Releases are published to `ghcr.io/brostro/tessra` for amd64 and arm64; see [docs/releasing.md](docs/releasing.md).

## Backup and restore

```bash
docker compose exec tessra dotnet Tessra.Api.dll admin backup /backups/
docker compose stop tessra && docker compose run --rm tessra admin restore /backups/<file>
```

See [Backups and restoration](https://docs.tessra.dev/self-hosting/backups) and ADR 0008.

## Develop

Requirements: .NET SDK 10.0.4xx, Node 26, pnpm 11.

```bash
# API on :5080 (Development environment)
cd backend/Tessra.Api
dotnet run
# First run: complete setup with the secret in .data/bootstrap-secret

# SPA on :3000, proxying /api, /s/, /d/ and /health to :5080
cd frontend && pnpm install && pnpm dev
```

Use http://localhost:3000 in development; it is the configured base URL, so cookies and CSRF origin checks behave as in production.

To serve the built SPA from the API on one origin without Docker, run `pnpm generate`, copy `frontend/.output/public/*` into `backend/Tessra.Api/wwwroot/` (gitignored), and start the API with `Tessra__BaseUrl=http://localhost:5080`. Then open http://localhost:5080.

### Translations

- Dashboard: strings live in `frontend/i18n/locales/en.json`. To add a language, add its JSON file, an entry in `i18n.locales` in `nuxt.config.ts` and the matching Nuxt UI locale in `app.vue`.
- API errors: every problem response has a stable `code` (and `args` for values such as the upload limit). The dashboard shows `apiErrors.<code>` from the locale file; `detail` stays English for ShareX and other clients.
- Share, deletion and not-found pages: strings live in `backend/Tessra.Api/Resources/Sharing/SharePageStrings.resx`. Add `SharePageStrings.<culture>.resx` (for example `SharePageStrings.de.resx`) and the language is picked up from the dashboard's language cookie or `Accept-Language`, with English for anything missing.

### Database migrations

The schema is a versioned EF Core migration history in `backend/Tessra.Api/Data/Migrations`, applied at startup before the app serves requests. After changing the model, add a migration and commit it; a test fails if the model and migrations drift apart.

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project backend/Tessra.Api --output-dir Data/Migrations
```

Databases created by the 0.0 spike have no migration history and are refused at startup. Delete the data directory's `db` and `blobs` folders to start fresh.

Checks:

```bash
dotnet test Tessra.slnx
cd frontend && pnpm typecheck && pnpm generate
```

### Testing S3 locally

```bash
cp deployments/dev/seaweedfs-s3.json.example deployments/dev/seaweedfs-s3.json   # set a secret
docker compose --profile s3 up -d s3
docker compose exec s3 sh -c "echo 's3.bucket.create -name tessra' | weed shell"
# then set the Tessra__Storage__* variables in .env (see .env.example) and restart tessra
```

The S3 credentials can also be read from files, e.g. Docker secrets: set `Tessra__Storage__S3__AccessKeyFile` and `Tessra__Storage__S3__SecretKeyFile` instead of the plain values.

To check that storage works, open **Settings › Storage** and click **Test storage**. It writes a small probe object, reads it back and deletes it, and shows which step failed if one does.

To try the whole app on S3 in one step, with the bucket created for you and throwaway credentials:

```bash
docker compose -f deployments/dev/compose.s3.yaml up --build
# open http://localhost:8081; the setup secret is printed by:
docker compose -f deployments/dev/compose.s3.yaml exec tessra cat /data/bootstrap-secret
# when done (removes its data):
docker compose -f deployments/dev/compose.s3.yaml down -v
```

### Running the S3 contract tests

`dotnet test` always runs the storage contract tests (ADR 0006) against local storage. To run them against S3 as well, start the same SeaweedFS that CI uses and point the tests at it. PowerShell:

```powershell
docker run -d --rm --name tessra-test-s3 -p 8333:8333 `
  -v "${PWD}/deployments/ci/seaweedfs-s3.json:/etc/seaweedfs/s3.json:ro" `
  chrislusf/seaweedfs:4.55 server -dir=/data -s3 -s3.port=8333 -s3.config=/etc/seaweedfs/s3.json
$env:TESSRA_TEST_S3_SERVICE_URL = "http://localhost:8333"
$env:TESSRA_TEST_S3_ACCESS_KEY = "tessra-ci"
$env:TESSRA_TEST_S3_SECRET_KEY = "tessra-ci-throwaway-secret"
dotnet test Tessra.slnx --filter StorageContractTests
docker stop tessra-test-s3
```

Any other S3-compatible service works the same way, with `TESSRA_TEST_S3_BUCKET` (default `tessra-test`) naming a bucket the tests may write to and `TESSRA_TEST_S3_REGION` (default `us-east-1`) the signing region. Set `TESSRA_TEST_S3_CONDITIONAL_WRITES=false` for a service that rejects `If-None-Match`. A token scoped to one existing bucket is enough. For Cloudflare R2, use a separate test bucket:

```powershell
$env:TESSRA_TEST_S3_SERVICE_URL = "https://<account_id>.r2.cloudflarestorage.com"
$env:TESSRA_TEST_S3_REGION = "auto"
$env:TESSRA_TEST_S3_BUCKET = "tessra-test"
$env:TESSRA_TEST_S3_ACCESS_KEY = "<Access Key ID>"
$env:TESSRA_TEST_S3_SECRET_KEY = "<Secret Access Key>"
dotnet test Tessra.slnx --filter "StorageContractTests|ServingTests|BackupTests"
```

## License

To be decided (see `PROJECT.md` §17).
