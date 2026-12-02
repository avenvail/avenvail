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

To add background jobs or file processors, see [Plugin development](https://docs.tessra.dev/development/plugins).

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

Running from source, checks, migrations, translations and S3 testing are in [Local development](https://docs.tessra.dev/development). To write a plugin, see [Plugin development](https://docs.tessra.dev/development/plugins).

## License

To be decided (see `PROJECT.md` §17).
