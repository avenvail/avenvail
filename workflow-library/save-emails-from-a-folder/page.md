---
title: Save emails from a mailbox folder
summary: Keep every new email in one mailbox folder as a searchable file in your library, with its attachments inside.
guide: /guides/bills-from-email
related: [save-pdf-attachments-from-email, put-bills-on-your-home-assistant-calendar, remind-me-when-bills-are-due]
---

Each new email that lands in one folder of your mailbox is saved to Avenvail as the original message, attachments included, so you can find it by its text long after you've cleaned out the mailbox.

It suits email where the message itself is what you want to keep, such as an electricity bill without a PDF, a booking confirmation or a receipt. Avenvail only reads the mailbox: nothing is moved, marked as read or deleted.

## Make it yours

- Sort by month: set **Subfolders** in **Save file** to `{{ trigger.receivedAt | date: 'yyyy-MM' }}`. Leave it empty if another workflow watches the folder, because that one only sees files directly in it.
- Tag what you save: add a tag under **Tags** in **Save file**.
- Get told about it: add **Send notification** after **Save file** and use the email's subject in the message.

## Set it up

- Connect the mailbox first. Gmail and most other providers need an app password; the [email inbox docs](https://docs.avenvail.dev/connections/email-inbox) show where to make one.
- In your mail app, make a rule that sorts the email you want into its own folder or label, then choose that folder in **Mailbox folder**.
