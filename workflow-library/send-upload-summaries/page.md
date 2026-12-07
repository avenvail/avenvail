---
title: Send a summary of each upload to Discord or ntfy
summary: Summarize each new image in a sentence and send it with the file's name to Discord, Slack, Telegram, ntfy or any other notification connection.
guide: /guides/discord-notifications
related: [describe-and-tag-images]
---

When files arrive from several machines, an upload request or other people, a notification with only a file name doesn't tell you whether it matters. This template summarizes each new image in a sentence and sends it with the name to Discord, Slack, Telegram, ntfy or another notification connection.

## Make it yours

- Skip the AI: remove the **AI summarize** step and send the file name, size and a share link instead.
- Only notify for some uploads: set the trigger's **Folder**, so only files uploaded there send a message.
- Send it somewhere else: switch the notification connection to Slack, Telegram, ntfy, Gotify or Apprise. The message stays the same.
- Add a link: create a share link first with **Create share link** and put it in the message.
