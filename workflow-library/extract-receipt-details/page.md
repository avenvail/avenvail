---
title: Extract receipt details from photos
summary: Check each new image for a receipt, read its merchant, date and total into fields you can sort and filter by, and file it in a Receipts folder.
guide: /guides/extract-receipts
related: [sort-and-tag-screenshots]
---

## The problem

Receipts end up as photos named `IMG_4471.jpg`, mixed in with everything else you upload. When you need one for a refund, a warranty claim or your taxes, you open them one at a time until you find it.

A folder helps, but you still can't sort by date or add up what you spent without typing every receipt in by hand.

## Make it yours

- Read more: add a currency or a payment method to the **AI extract** step, with a field for each.
- File by month: change **Move to folder** to build a path such as `Receipts/2026/12` from the receipt date, as the [receipts guide](https://docs.avenvail.dev/guides/extract-receipts) does.
- Keep it on your own hardware: use a local model through Ollama for the AI connection. Small vision models read clear receipts well; check a few results against the photo.
- Send receipts on: add **Send email** after the move to forward each one to your accountant.

## Set it up

- Images that aren't receipts are left where they are, so you can run it on every upload.
- The values go in custom fields, so you can filter **Files** by them, such as `total>50` or `merchant:costco`.
