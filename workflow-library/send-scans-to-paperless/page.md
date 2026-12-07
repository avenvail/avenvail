---
featured: 3
title: Send scanned documents to Paperless-ngx
summary: Send every PDF or scan in your Scans folder to Paperless-ngx, and keep a link to the document on the file.
related: [extract-receipt-details, make-images-searchable]
---

Automatically send every PDF or scan you upload to the Scans folder to Paperless-ngx, and keep a link to the filed document on the file.

Paperless reads, tags and files the document as it always does; Avenvail keeps the original and a link to it.

## Make it yours

- Send documents from anywhere, not just one folder: clear the trigger's **Folder**.
- Give Paperless a head start: set **Correspondent**, **Document type** or **Tags** on **Send to Paperless**, such as a document type of *Scan*.
- Keep only one copy: add **Move to trash** after **Send to Paperless**, so Paperless holds the document and Avenvail doesn't.

## Set it up

- Create an API token in Paperless (your profile › API auth token), then add a Paperless connection with your Paperless address and the token.
