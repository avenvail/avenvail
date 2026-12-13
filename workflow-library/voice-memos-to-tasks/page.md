---
title: Turn voice memos into tasks
summary: Transcribe each voice memo, name it after what you said, and get a notification with the to-dos it mentions.
related: [meeting-notes-from-recordings, remind-me-when-bills-are-due]
---

Automatically turn the voice memos you record on your phone into a to-do list: upload a memo to Voice memos, or let a watched folder pick it up, and Avenvail transcribes it, renames it after what you said, and sends you the tasks it mentions as a checklist, through ntfy, Gotify, Discord or any other notification connection.

The tasks are also saved with the memo as a *Tasks* attachment, and the transcript stays with it, so search finds the memo by any word you said. Memos without speech are tagged *No speech*, and a memo longer than your AI model takes is tagged *Too long for AI* instead of being read in part, so a task near the end is never missed.

## Make it yours

- Send the tasks somewhere you keep them: replace **Send notification** with a **Send webhook** step to your to-do app, or a **Send email** step to an address that creates tasks.
- Keep memos sorted: add a **Move to folder** step after the rename, such as to a folder for each month.
- Change what you get: edit the instructions in the second **AI generate text** step, such as asking for a short summary above the checklist.
- Keep it on your own hardware: Avenvail Transcription runs on your server, and Ollama with a small language model is enough for the names and tasks.

## Set it up

- Add a transcription connection, such as [Avenvail Transcription](https://docs.avenvail.dev/transcription/setup), or leave the template's connection empty to use the one set for the instance.
- Add a notification connection, such as [ntfy](https://docs.avenvail.dev/connections/notifications), to get the tasks on your phone.
- Get memos from your phone into Voice memos with the share sheet, the [iOS shortcut](https://docs.avenvail.dev/getting-started/phone-and-desktop-app#share-from-iphone-and-ipad-with-a-shortcut) or a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) synced by Syncthing.
