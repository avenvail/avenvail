# Avenvail press kit

Logos, screenshots and copy for directory listings, articles and anything else that writes about Avenvail.

## Name and description

- Name: **Avenvail** (the wordmark is lowercase: avenvail)
- Category: Self-hosted file library
- Tagline: Simple to start. Powerful by choice.
- Short description: Upload, organize, share and automate your files in one lightweight, self-hosted app. Use it as a simple file uploader, a searchable library, or a powerful automation platform.
- Longer description: Avenvail is an open-source, self-hosted file library for uploading, organizing, sharing and automating your files. Use it as a lightweight ShareX uploader, a searchable personal file library, an automated file processing platform, or all three. It runs in one Docker container with no external database, cache or queue server, uses about 150 MB of RAM at idle, and goes from Docker to ShareX uploads in under a minute. AI providers, OCR and media workers, and the MCP server are opt-in.
- License: AGPL-3.0-or-later
- Website: https://avenvail.dev
- Documentation: https://docs.avenvail.dev
- Source: https://github.com/avenvail/avenvail

## Logo

`on-light` files are for white or light backgrounds, `on-dark` files for dark ones.

| File | Use |
| --- | --- |
| `logo/avenvail-mark-on-*-512.png`, `-1024.png` | The A+V mark on a transparent background. Use this for app icons in directory listings. |
| `logo/avenvail-icon-on-*-512.png`, `-1024.png` | The mark on a solid square, for places that don't accept transparency. |
| `logo/avenvail-logo-on-*.png` | The mark with the avenvail wordmark. |
| `logo/avenvail-mark-on-*.svg` | Vector mark in one colour scheme. |
| `logo/avenvail-mark.svg` | Vector mark that follows the system light or dark mode, like the favicon. |

Colours:

| | Light backgrounds | Dark backgrounds |
| --- | --- | --- |
| Mark | `#7560C5` | `#A394E9` |
| Wordmark | `#18181B` | `#FAFAFA` |
| Icon background | `#FFFFFF` | `#101014` |

The V is drawn at 65% opacity. Please don't recolour, stretch or rearrange the mark.

## Screenshots

`screenshots/` has PNG copies of the website screenshots (2880 px wide for full-window shots), each in light and dark:

| File | Shows |
| --- | --- |
| `library` | The library with folders, files and a receipt open in the inspector |
| `editor` | The workflow editor |
| `run` | The steps of a finished workflow run, with settings and outputs |
| `search` | Search with filters |
| `inspector` | A file's tags, fields and OCR text in the inspector |
| `shares` | Shared links with access, expiry, views and downloads |
| `share-page` | A public share page |
| `mobile-library` | The library on a phone |

Every business, name and number in them is invented, and the photos are public domain (see `website/screenshots/photos.json`).

## Updating

Everything here is generated. After `pnpm screenshots` in `website/`, run `pnpm press-kit` there to rebuild this folder from `frontend/public/favicon.svg` and `website/public/screenshots/`.
