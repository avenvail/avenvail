---
title: Get notified when an upload is quarantined
summary: When an upload workflow fails and holds a file in quarantine, Avenvail tells you which file, which workflow and why.
related: [optimize-screenshots]
---

Know the moment an upload is held in quarantine, with the file, the workflow and the reason in one notification.

Upload workflows run before a file is saved. When one fails, the upload waits in quarantine and is deleted after a while unless you act. This workflow makes sure you never miss one.

## Make it yours

- Only hear about some uploads: set **File types** on the trigger, such as images or documents.
- Get it somewhere else: use an email connection with **Send email**, or post it to a chat with **Send notification** on Discord, Slack or Telegram.
- Keep a record: add **Send email** to a shared inbox as well, so a teammate can retry the upload.

## Set it up

- Add a notification connection, such as ntfy, Discord or Telegram, for where the alert is sent.
- The alert only fires for upload workflows (the ones that start with **File received**) whose **When a run fails** option is **Quarantine**.
