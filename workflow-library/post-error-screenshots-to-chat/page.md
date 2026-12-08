---
title: Post error screenshots to your team chat
summary: Screenshots that show an error, exception or failed build are tagged and posted to Slack, Discord or Telegram with the text Avenvail read from them.
guide: /guides/searchable-screenshots
related: [make-images-searchable, post-tagged-files-to-chat, sort-and-tag-screenshots]
---

Take a screenshot of an error and your team sees it in chat seconds later, with the error text under it, while every other screenshot just becomes searchable.

Avenvail reads the text with OCR on your server, so it needs no AI. Only screenshots in your Screenshots folder are read, and only those that mention an error, exception, traceback, failure or crash anywhere in their text are posted.

## Make it yours

- Change what counts: edit the pattern in the **Condition**, such as adding *timeout* or *500*, or match your app's own error codes.
- Narrow it further: add a rule that the file name starts with your ShareX prefix.
- Share a link instead of the file: add **Create share link** and post its link with **Send notification**.

## Set it up

- Point your ShareX token or upload profile at the Screenshots folder. Photos and other images elsewhere in your library are never read or posted.
- It needs the [Avenvail OCR worker](https://docs.avenvail.dev/ocr) or a hosted OCR service, and a Slack, Discord or Telegram connection that can post files.
