---
title: Optimize screenshots on upload
summary: Convert each uploaded screenshot to WebP and remove its metadata before it's saved, so it takes a fraction of the space. No AI.
related: [sort-and-tag-screenshots, make-images-searchable]
---

Automatically convert every PNG or JPEG you upload to WebP and remove its metadata before it's saved, so screenshots take a fraction of the space and share nothing extra.

It runs while the upload is received, so the link ShareX copies already points to the smaller file. It uses no AI.

## Make it yours

- Keep the original format: replace **Convert image** with **Compress image**, which keeps PNGs lossless.
- Make large images smaller too: add **Resize image** before **Save file** with a **Max width** such as 2560.
- Only optimize screenshots, not photos: set the trigger's **Tokens** to the API token ShareX uses.

## Set it up

- This is an intake workflow: it decides how an upload is saved. Turning it on applies it to new uploads that match its file types.
