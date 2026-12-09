# Avenvail press kit

Logos, screenshots and copy for directory listings, articles and anything else that writes about Avenvail.

## Name and description

- Name: **Avenvail** (the wordmark is lowercase: avenvail)
- Tagline: Your files. Your infrastructure. Your workflows.
- Short description: Capture, organize, share and automate your files with a self-hosted library that belongs to you.
- Longer description: Avenvail is an open-source, self-hosted file library for uploading, finding, sharing and automating your files. Upload from the browser, your phone, a watched folder or the API, and it works great as a ShareX server too. It runs as one container with one data volume, keeps files on local disk or in an S3-compatible bucket, and needs no external database, cache or queue.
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
