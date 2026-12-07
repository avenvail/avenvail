---
title: File receipts when they're paid
summary: Move a receipt to Paid receipts as soon as you set its Status field to Paid.
related: [extract-receipt-details]
---

Move a receipt to Paid receipts as soon as you set its Status to Paid, so the receipts you still owe are the ones left.

It runs on **Field changed**, so it works however the field is set: in the file's details, in bulk, or from another workflow.

## Make it yours

- Pair it with Extract receipt details: add **Set field** to that workflow to set Status to *To pay*, and this one files each receipt once it's paid.
- Add more stages: give Status more choices, such as *Reimbursed*, and add a **Switch** with a folder for each.
- Get a monthly folder: set **Subfolders** on **Move to folder**, such as `{{ run.startedAt | date: 'yyyy-MM' }}`.

## Set it up

- The template creates the Status field with *To pay* and *Paid*, or uses yours if it has those choices.
