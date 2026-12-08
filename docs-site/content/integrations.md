---
title: Integrations
description: Connect Avenvail to outside services, sort and read files with AI, recognize text with OCR, and add video and audio details with the media worker.
---

Workflows reach other services through **connections**, and the optional OCR and media workers add what Avenvail can't do on its own. Everything here is opt-in: nothing leaves your server until you add a connection or a worker and use it in a workflow.

## Common tasks

::card-group
  :::card
  ---
  title: Add a connection
  icon: i-lucide-plug
  to: /connections
  ---
  Store a service's address and credentials once, encrypted, and pick it in any step.
  :::

  :::card
  ---
  title: Connect an AI provider
  icon: i-lucide-sparkles
  to: /connections/ai-providers
  ---
  Ollama on your own machine, OpenAI, Anthropic, Gemini or a gateway such as OpenRouter.
  :::

  :::card
  ---
  title: Sort and read files with AI
  icon: i-lucide-tags
  to: /ai
  ---
  Classify, extract, describe, detect and suggest tags with a model you choose.
  :::

  :::card
  ---
  title: Make images and scans searchable
  icon: i-lucide-scan-text
  to: /ocr
  ---
  Read the text in screenshots, receipts and scanned PDFs, locally or with a hosted service.
  :::

  :::card
  ---
  title: Copy files to storage
  icon: i-lucide-hard-drive-upload
  to: /connections/storage
  ---
  Nextcloud, a NAS or any WebDAV server, or an S3-compatible bucket such as R2.
  :::

  :::card
  ---
  title: Get notified
  icon: i-lucide-bell
  to: /connections/notifications
  ---
  Telegram, Slack, ntfy, Gotify, Apprise and email.
  :::

  :::card
  ---
  title: Send photos and documents on
  icon: i-lucide-images
  to: /connections/photos-and-documents
  ---
  Immich albums and Paperless-ngx.
  :::

  :::card
  ---
  title: Add video thumbnails
  icon: i-lucide-film
  to: /media
  ---
  Thumbnails, durations and codecs for video and audio with the media worker.
  :::
::
