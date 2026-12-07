---
title: Send a summary of each upload to Discord or ntfy
summary: Summarize each new image in a sentence and send it with the file's name to Discord, Slack, Telegram, ntfy or any other notification connection.
guide: /guides/discord-notifications
related: [describe-and-tag-images]
---

## The problem

When files come in from several machines, a shared upload request or other people on your server, you only find out what arrived by opening Avenvail and looking.

A notification with just the file name doesn't help much either: `Screenshot 2026-12-07 101500.png` tells you nothing about whether it matters.

## Make it yours

- Skip the AI: remove the **AI summarize** step and send the file name, size and a share link instead.
- Only notify for some uploads: set the trigger's **Folder**, so only files uploaded there send a message.
- Send it somewhere else: switch the notification connection to Slack, Telegram, ntfy, Gotify or Apprise. The message stays the same.
- Add a link: create a share link first with **Create share link** and put it in the message.
