---
title: File receipts you photograph with your phone
summary: Photograph a receipt and it's spotted among your phone's photos, filled in with the merchant, date and total, named, filed by year, and reported back to you.
guide: /guides/sync-files-in
related: [extract-receipt-details, file-paid-receipts, back-up-phone-photos-to-immich]
---

Photograph a receipt and forget it: Avenvail finds it among the photos your phone syncs in, fills in the merchant, date and total, names it and files it by year, then tells you what it filed.

Your phone syncs its camera folder to the server with Syncthing or a similar app, and a watched folder brings the photos into Phone camera. Holiday photos stay where they are; only receipts move.

## Make it yours

- Track the category too: add a **Category** field to **AI extract**, such as groceries or fuel, and a **Set field** step for it.
- Review before filing: replace **Move to folder** with **Add tags** for a *to-review* tag, and move them yourself.
- Mark them paid: add **Set field** with your **Status** field set to *Paid*, and pair it with [File receipts when they're paid](/workflows/file-paid-receipts).
- Keep it on your phone's network: Ollama with a vision model reads receipts without sending them anywhere.

## Set it up

- Sync your phone's camera folder to the server and add a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) that imports into Phone camera. The [sync guide](https://docs.avenvail.dev/guides/sync-files-in) walks through Syncthing.
- Choose a notification connection that reaches your phone, such as ntfy or Pushover, so the report arrives where you took the photo.
