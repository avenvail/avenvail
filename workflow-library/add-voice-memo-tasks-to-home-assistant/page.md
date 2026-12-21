---
title: Add voice memo tasks to a Home Assistant to-do list
summary: Record a rambling voice memo and every task in it becomes its own item on a Home Assistant to-do list, while the memo and its transcript stay searchable in your library.
related: [voice-memos-to-tasks, remind-me-before-warranties-run-out]
---

Home Assistant's voice assistant can add one item to a list when you say exactly that. A memo recorded on a walk home is different: two minutes of thinking out loud with five things to do somewhere in it. Upload it to Voice to-dos, or let a watched folder pick it up, and Avenvail transcribes it, finds each task you mentioned, and adds each one as its own item on a Home Assistant to-do list, such as the household list everyone sees.

The memo isn't lost once the tasks are out. It's renamed after what you said, such as *Budget review prep*, and its transcript stays with it, so search finds the memo by any word in it when you want to hear what you actually said. Each to-do item names the memo it came from.

Memos without tasks add nothing. Memos without speech are tagged *No speech*, and a memo longer than your AI model takes is tagged *Too long for AI* instead of being read in part, so a task near the end is never missed.

## Make it yours

- Use another list for errands: change **To-do list** to a shopping list, and the instructions in **AI extract** to look for things to buy.
- Hear about it on your phone: add **Send to the Home Assistant app** after **Add Home Assistant to-do**, with a message such as `{{ steps.add.count }} tasks from {{ steps.rename.name }}`.
- Keep memos sorted: add a **Move to folder** step after the rename, such as to a folder for each month.
- Keep it on your own hardware: Avenvail Transcription runs on your server, and Ollama with a small language model is enough for the names and tasks.

## Set it up

- Add a transcription connection, such as [Avenvail Transcription](https://docs.avenvail.dev/transcription/setup), or leave the template's connection empty to use the one set for the instance.
- In Home Assistant, add a to-do list that takes new items, such as a **Local to-do** list, and put its entity id in **To-do list**.
- Get memos from your phone into Voice to-dos with the share sheet, the [iOS shortcut](https://docs.avenvail.dev/getting-started/phone-and-desktop-app#share-from-iphone-and-ipad-with-a-shortcut) or a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) synced by Syncthing.
