---
title: Sort and tag documents from an inbox folder
summary: File each PDF, Word or other document in your Inbox under Documents by what it is, such as Bills, Contracts or Insurance, and tag it.
related: [send-scans-to-paperless, organize-files-by-type]
---

Automatically read each document that lands in your Inbox, file it under Documents by what it is, such as Bills, Contracts or Insurance, and tag it.

Point a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders), a scanner's share or your own uploads at Inbox, and paperwork sorts itself. Avenvail reads the text the document already contains, so only that text goes to your AI model.

## Make it yours

- Use your own folders: edit the categories in the **AI classify** step. Each one becomes a folder under *Documents*, and its description tells the model what belongs there.
- Read scans too: connect **Extract text** to the **No text** exit of **Read document text**, and send its text to **AI classify**.
- Send some to Paperless-ngx: add a **Switch** on the category after **AI classify**, with **Send to Paperless** on the branches you file there.
- Keep it on your own hardware: Ollama with a small language model is enough for sorting by text.

## Set it up

- To fill Inbox from a folder on your server, add a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) that imports into Inbox.
