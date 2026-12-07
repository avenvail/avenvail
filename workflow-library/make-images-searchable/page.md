---
title: Make screenshots searchable by the text in them
summary: Read the text in every new image with OCR and keep it with the file, so searching for a word finds the screenshot that shows it. Runs on your own server with no AI.
guide: /guides/searchable-screenshots
---

A screenshot's name says when it was taken, not what it shows. This template reads the text in every new image with OCR and keeps it with the file, so searching for an order number, an error message or an address finds the screenshot that shows it.

## Make it yours

- Also run it on scanned PDFs: add `application/pdf` to the trigger's file types. Hosted OCR connections read scanned pages; the local worker reads images only.
- Only read screenshots, not photos: set the trigger's **Folder** to the one ShareX uploads to.
- Read another language: add it to the local worker, then choose it as **Language** on the **Extract text** step. Hosted OCR finds the language itself.
- Tag files that had text: add **Add tags** after **Add attachment** with a tag such as *has-text*, so you can filter for them.

## Set it up

- If you don't have an OCR connection yet, run the [local OCR worker](https://docs.avenvail.dev/ocr/setup) next to Avenvail, or add a hosted one such as Google Cloud Vision.
- Existing images aren't read until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
