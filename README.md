# Avenvail

**Simple to start. Powerful by choice.**

Avenvail is an open-source, self-hosted file library. Some people only want a ShareX server, some want a place to keep and search their documents, and some want files sorted automatically as they arrive. It handles each of those on its own, so use as much of it as you like.

It runs in a single Docker container with SQLite, so there's no database server to set up, and it sits at about 150 MB of RAM when idle. The setup wizard writes your ShareX config for you.

**From Docker to ShareX uploads in under a minute.**
[Watch a complete installation in 57 seconds.](https://avenvail.dev/#install-video)

AI providers, the OCR and media workers, and the MCP server are opt-in. Nothing else needs them.

**[Website](https://avenvail.dev)** · **[Documentation](https://docs.avenvail.dev)** · **[Install](https://docs.avenvail.dev/getting-started/installation)** · **[Demo](https://demo.avenvail.dev)** · **[Compare](https://docs.avenvail.dev/comparisons)** · **[Press kit](press-kit)**

<p align="center">
  <img src="https://raw.githubusercontent.com/avenvail/avenvail/main/website/public/screenshots/library-light@2x.webp" alt="The Avenvail library: screenshots, receipts, photos and documents in folders, with a receipt selected and its tags, fields and OCR text in the inspector." width="900">
</p>

## Features

- **Uploading.** ShareX, the web app, your phone's share sheet and the API all work. Large browser uploads resume after a dropped connection, and a watched folder picks up whatever Syncthing, a scanner or rclone leaves on the server.
- **Finding things.** Use folders, tags and your own typed fields. Search reads the text inside PDFs, Office files, e-books and emails, and duplicates are flagged. Most files, including photos, PDFs, Word documents and video, open in the browser.
- **Sharing.** Links are unlisted and can expire, need a password or stop after a set number of downloads. You choose how they look when pasted into Discord or Slack. Folders download as ZIPs, and upload requests let people without an account send you files. Pastes and short links are built in.
- **Workflows.** Build them on a visual canvas and run them on upload, on a schedule or from a webhook. Steps cover image edits, AI classification and extraction, OCR, notifications, and copies to Paperless-ngx, Immich, WebDAV or S3. Start from one of the [ready-made templates](https://avenvail.dev/workflows) if you'd rather not begin with a blank canvas.
- **AI assistants.** An optional MCP server, off by default, lets Claude, ChatGPT, Cursor or a local model search your library and run the workflows you allow. Its token only gets the permissions you give it.
- **Accounts and moving in.** Multiple users, single sign-on through any OpenID Connect provider or your reverse proxy, passkeys and two-factor codes. Backups and restore are built in, and you can import from Zipline, XBackBone or a plain folder.

<p align="center">
  <img src="https://raw.githubusercontent.com/avenvail/avenvail/main/website/public/screenshots/editor-light@2x.webp" alt="The workflow editor: File uploaded, then a Condition on the file name. True goes to Rename and Move to folder, false goes to Add tags." width="900">
</p>

## Quick start

You need a Linux server (`amd64` or `arm64`) with Docker Compose. In an empty folder, download [`compose.yaml`](compose.yaml) and the example settings:

```bash
curl -fsSLO https://raw.githubusercontent.com/avenvail/avenvail/main/compose.yaml
curl -fsSL https://raw.githubusercontent.com/avenvail/avenvail/main/.env.example -o .env
```

In `.env`, set the address people will use to reach it:

```dotenv
Avenvail__BaseUrl=https://files.example.com
```

Then start it and read the one-time setup secret:

```bash
docker compose up -d
docker compose exec avenvail cat /data/bootstrap-secret
```

To update: back up, read the [release notes](https://github.com/avenvail/avenvail/releases) (`latest` can move to a new minor version, which may migrate the database), then `docker compose pull && docker compose up -d`. See [Upgrades](https://docs.avenvail.dev/getting-started/updating).

Open your base URL, enter the secret and create the administrator. Before exposing it, put Avenvail behind a reverse proxy that terminates HTTPS, such as Caddy or nginx: see [Reverse proxies and HTTPS](https://docs.avenvail.dev/self-hosting/reverse-proxy). [Installation](https://docs.avenvail.dev/getting-started/installation) covers image tags, updates, backups and what lives in `/data`, and [ShareX](https://docs.avenvail.dev/getting-started/sharex) connects your first client. Guides and templates for [Unraid](https://docs.avenvail.dev/self-hosting/unraid), [CasaOS and ZimaOS](https://docs.avenvail.dev/self-hosting/casaos) and a [DigitalOcean installer script](https://docs.avenvail.dev/self-hosting/digitalocean) are also available.

## Layout

```text
backend/Avenvail.Api      ASP.NET Core (.NET 10) API, storage, auth, share pages
backend/Avenvail.Plugins  Contracts for plugins: jobs, events, file processors, workflow nodes
backend/plugins/          Plugins compiled into the server (core steps, images, document text, AI, OCR, media, Discord, Telegram and Slack, HTTP)
backend/Avenvail.Tests    xUnit integration tests (real SQLite + local storage)
frontend/                 Nuxt 4 SPA dashboard (Nuxt UI)
frontend/demo/            Public demo: the dashboard with the API answered in the browser
workers/ocr/              Optional OCR worker (Tesseract)
workers/media/            Optional media worker (ffmpeg): video thumbnails and media details
workers/shared/           Code both workers share, such as running their command-line tools safely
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

Then open http://localhost:8080 and read the setup secret with `docker compose -f compose.dev.yaml exec avenvail cat /data/bootstrap-secret`. `compose.yaml` is the install file and only pulls published images; `compose.dev.yaml` builds from the checkout and has the development services. Checks, migrations, translations and S3 testing are in [Local development](https://docs.avenvail.dev/development). To add background jobs, file processors or workflow steps, see [Plugin development](https://docs.avenvail.dev/development/plugins). The documentation site runs with `docker compose -f compose.dev.yaml up docs` on http://localhost:3001; see [`docs-site/README.md`](docs-site/README.md). Releases are described in [`docs/releasing.md`](docs/releasing.md).

To translate Avenvail into your language, use [Hosted Weblate](https://hosted.weblate.org/projects/avenvail/); no Git needed.

[![Translation status](https://hosted.weblate.org/widget/avenvail/svg-badge.svg)](https://hosted.weblate.org/projects/avenvail/)

To report a security issue, see [`SECURITY.md`](SECURITY.md).

## License

Copyright © 2026 Brendan Ostrom. Avenvail is free software, released under the [GNU Affero General Public License v3.0 or later](LICENSE). If you run a modified version for other people over a network, you must offer them its source code. Releases up to and including 0.10.0 were published under the MIT License, and those copies stay under it.
