---
title: Save PDF attachments from email
summary: New email with a PDF attached puts the PDF in your Bills folder, as its own file and without the logos.
guide: /guides/bills-from-email
related: [put-bills-on-your-home-assistant-calendar, remind-me-when-bills-are-due, save-emails-from-a-folder]
---

When an email with a PDF arrives in the mailbox folder you choose, each PDF in it is saved to Bills as its own file, so an invoice reaches your library without you downloading it.

Signature logos and other attachments stay behind, and Avenvail checks what a file contains instead of trusting its name. Your mailbox isn't changed. Templates that work on files in Bills, such as the one that puts due dates on a calendar, pick the PDFs up from there.

## Make it yours

- Save other files too: add types under **File types** in both the trigger and **Save email attachments**, such as images for photographed receipts.
- Name files after the email: start a second workflow with **File uploaded** on *Bills* and rename each file with `{{ subject.email.subject | default: 'Bill' }} - {{ subject.name }}`.
- Skip small files: set **Smallest size (KB)** in **Save email attachments**.

## Set it up

- Connect the mailbox first. Gmail and most other providers need an app password; the [email inbox docs](https://docs.avenvail.dev/connections/email-inbox) show where to make one.
- In your mail app, make a rule that sorts bills into their own folder or label, then choose that folder in **Mailbox folder**.
