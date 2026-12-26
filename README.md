# Avenvail

Avenvail is an open-source, self-hosted file library for uploading, organizing, sharing, and automating your files. Use it as a ShareX uploader, a searchable personal library, a way to automate your files, or all three. AI, workers, and MCP server stay off unless you enable them.

Avenvail runs in a single Docker container with no external database, cache, or queue server, and uses about 190 MB of RAM at idle. The setup wizard generates your ShareX configuration for you.

**[Website](https://avenvail.dev)** · **[Documentation](https://docs.avenvail.dev)** · **[Install](https://docs.avenvail.dev/getting-started/installation)** · **[Demo](https://demo.avenvail.dev)** · **[Compare](https://docs.avenvail.dev/comparisons)** · **[Press kit](press-kit)**

<p align="center">
  <img src="https://raw.githubusercontent.com/avenvail/avenvail/main/website/public/screenshots/library-light@2x.webp" alt="The Avenvail library: screenshots, receipts, photos and documents in folders, with a receipt selected and its tags and fields in the inspector." width="900">
</p>

<p align="center">
  <img src="https://raw.githubusercontent.com/avenvail/avenvail/main/website/public/screenshots/editor-light@2x.webp" alt="The workflow editor: File uploaded, then a Condition on the file name. True goes to Rename and Move to folder, false goes to Add tags." width="900">
</p>


**[Watch a full install from Docker to ShareX uploads in 57 seconds](https://avenvail.dev/#install-video)**  


## Features

- **Uploading:** Upload from ShareX, Flameshot, Spectacle, ishare, the web app, your phone's share sheet, or the HTTP API with scoped tokens. Large browser uploads resume automatically after a dropped connection, and watched folders pick up files dropped on the server by Syncthing, a scanner, or rclone. Connect a Gmail or other IMAP inbox to save new emails and their attachments automatically.
- **Organizing, search, and previews:** Organize files with folders, tags, and typed custom fields, and spot exact duplicates. Full-text search and filters cover filenames, metadata, and the text inside PDFs, Office files, e-books, and emails. Preview photos, PDFs, Word documents, video, audio, and text in the browser, with thumbnails for images and PDFs and text previews for Office files, e-books, and emails. Adding the optional media worker generates video thumbnails, reads durations, codecs, and frame rates, and runs the video and audio workflow steps. The optional transcription worker (whisper.cpp), or a speech-to-text server such as Speaches or LocalAI, turns recordings into searchable transcripts with captions and subtitle files.
- **Sharing and link tools:** Create unlisted share links with optional passwords, expiry dates, or download limits, and see views and downloads on one page. Set the title, description, site name, and accent color shown when links are pasted into Discord, Slack, or Telegram. Share folders and multi-file selections as ZIP downloads, paste text or code onto syntax-highlighted pages, shorten URLs under `/l/`, and collect files from people without an account through upload requests.
- **Workflows and automation:** Process uploads before they're saved, or run workflows on existing library files and pastes. Steps cover image processing, video and audio editing (compress, convert, trim, resize, make GIFs, extract audio or frames), AI classification and extraction, OCR for images and scanned PDFs, transcription, notifications and webhooks, Home Assistant (phone notifications, calendars, to-dos, and camera snapshots), posting files to Telegram, Slack, or Discord, and copying to WebDAV, S3, Immich, and Paperless-ngx. Trigger workflows on upload, on a schedule, when an email arrives, or from an inbound webhook, and start from ready-made templates in the app or at [avenvail.dev/workflows](https://avenvail.dev/workflows).
- **AI assistants (MCP):** Connect Claude, ChatGPT, Cursor, or a local model through the optional MCP server (off by default) to search, read, and organize your library and run workflows you allow, limited to the permissions you give its token.
- **Accounts, auth, and migration:** Supports multiple users, single sign-on with Pocket ID, Authentik, Authelia, Keycloak, or any OpenID Connect provider, and proxy auth with Authelia, Authentik, Cloudflare Access, or Tailscale. Includes two-factor codes, passkeys, built-in backup and restore, and importers for Zipline, XBackBone, and plain folders.


## Quick start

You need Docker with Compose on an `amd64` or `arm64` machine. A Linux server or NAS works, and so does Docker Desktop on Windows or macOS. In an empty folder, download [`compose.yaml`](compose.yaml) and the example settings:

```bash
curl -fsSLO https://raw.githubusercontent.com/avenvail/avenvail/main/compose.yaml
curl -fsSL https://raw.githubusercontent.com/avenvail/avenvail/main/.env.example -o .env
```

In `.env`, set the URL you'll use to access Avenvail:

```dotenv
Avenvail__BaseUrl=https://files.example.com
```

Start the container and read the one-time setup secret:

```bash
docker compose up -d
docker compose exec avenvail cat /data/bootstrap-secret
```

Open your base URL, enter the secret, and create your admin account. Before exposing Avenvail publicly, put it behind a reverse proxy that handles HTTPS (such as Caddy or nginx); see [Reverse proxies and HTTPS](https://docs.avenvail.dev/self-hosting/reverse-proxy).

From there, the [Installation guide](https://docs.avenvail.dev/getting-started/installation) covers image tags, backups, and what lives in `/data`, and the [ShareX guide](https://docs.avenvail.dev/getting-started/sharex) walks through connecting your first client. There are also guides and templates for [Unraid](https://docs.avenvail.dev/self-hosting/unraid), [CasaOS and ZimaOS](https://docs.avenvail.dev/self-hosting/casaos), and a [DigitalOcean installer script](https://docs.avenvail.dev/self-hosting/digitalocean).

**Updating:** Back up first, check the [release notes](https://github.com/avenvail/avenvail/releases) (`latest` can move to a new minor version and run database migrations), then run `docker compose pull && docker compose up -d`. See [Upgrades](https://docs.avenvail.dev/getting-started/updating).

## Layout

```text
backend/Avenvail.Api      ASP.NET Core (.NET 10) API, storage, auth, share pages
backend/Avenvail.Plugins  Contracts for plugins: jobs, events, file processors, workflow nodes
backend/plugins/          Plugins compiled into the server (core steps, images, document text, AI, OCR, media, transcription, Discord, Telegram and Slack, HTTP)
backend/Avenvail.Tests    xUnit integration tests (real SQLite + local storage)
frontend/                 Nuxt 4 SPA dashboard (Nuxt UI)
frontend/demo/            Public demo: the dashboard with the API answered in the browser
workers/ocr/              Optional OCR worker (Tesseract)
workers/media/            Optional media worker (ffmpeg): video thumbnails, media details, video and audio steps
workers/transcribe/       Optional transcription worker (whisper.cpp): speech to text with timings
workers/shared/           Code every worker uses: auth and errors, uploads, scratch space, settings, running tools
deployments/              ShareX template, Unraid/CasaOS templates, image entrypoint, DigitalOcean installer, dev S3 config
docs-site/                User documentation site (Nuxt Content)
website/                  Project website at avenvail.dev, with the workflow template pages
workflow-library/         Official workflow templates, shared by the server, the demo and the website
press-kit/                Logos, icons and screenshots for writing about Avenvail
docs/                     Architecture decision records, workflow engine design, release process
```

## Development

To contribute, start with [`CONTRIBUTING.md`](CONTRIBUTING.md). To run from source:

```bash
cp .env.example .env      # set Avenvail__BaseUrl
docker compose -f compose.dev.yaml up --build
```

Open http://localhost:8080 and read the setup secret with `docker compose -f compose.dev.yaml exec avenvail cat /data/bootstrap-secret`. `compose.yaml` is for installs and pulls published images, while `compose.dev.yaml` builds from your checkout and includes the dev services.

- **Local setup, checks, migrations, translations, and S3 testing:** [Local development](https://docs.avenvail.dev/development)
- **Background jobs, file processors, and workflow steps:** [Plugin development](https://docs.avenvail.dev/development/plugins)
- **Documentation site:** runs on http://localhost:3001 with `docker compose -f compose.dev.yaml up docs` (see [`docs-site/README.md`](docs-site/README.md))
- **Releases:** [`docs/releasing.md`](docs/releasing.md)

To translate Avenvail into your language, use [Hosted Weblate](https://hosted.weblate.org/projects/avenvail/); no Git needed.

[![Translation status](https://hosted.weblate.org/widget/avenvail/svg-badge.svg)](https://hosted.weblate.org/projects/avenvail/)

To report a security issue, see [`SECURITY.md`](SECURITY.md).

## License

Copyright © 2026 Brendan Ostrom. Avenvail is free software, released under the [GNU Affero General Public License v3.0 or later](LICENSE). If you run a modified version for other people over a network, you must offer them its source code. Releases up to and including 0.10.0 were published under the MIT License, and those copies stay under it.
