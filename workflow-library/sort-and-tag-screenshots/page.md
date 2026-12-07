---
title: Sort, name and tag screenshots automatically
summary: File each new screenshot into a folder by what it shows, give it a name that says what's in it, and tag it, so a ShareX folder stays organized on its own.
guide: /guides/categorize-screenshots
related: [make-images-searchable, describe-and-tag-images]
---

ShareX names screenshots like `chrome_Xk2p9QzL.png` and drops them all in one place. This template files each new screenshot into a folder by what it shows, renames it after its content and tags it, so the pile stays organized without you sorting it.

## Make it yours

- Use your own folders: edit the categories in the **AI classify** step. Each one becomes a folder under *Screenshots*, and its description tells the model what belongs there.
- Keep your own names: remove the **AI generate text** and **Rename** steps if you'd rather keep the names ShareX gives.
- Only tag with tags you already have: set **When no tag fits** to skip instead of suggesting new ones.
- Run it on a local model: Ollama with a vision model keeps screenshots on your own hardware.
