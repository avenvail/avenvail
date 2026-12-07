---
featured: true
title: Sort, name and tag screenshots automatically
summary: Categorize screenshots, give them descriptive file names, and organize them into folders with relevant tags.
guide: /guides/categorize-screenshots
related: [make-images-searchable, describe-and-tag-images]
---

Automatically categorize screenshots, give them descriptive file names, and organize them into folders with relevant tags.

Works with screenshots from ShareX or any other upload client, so a folder of `chrome_Xk2p9QzL.png` files stays organized without you sorting it.

## Make it yours

- Use your own folders: edit the categories in the **AI classify** step. Each one becomes a folder under *Screenshots*, and its description tells the model what belongs there.
- Keep your own names: remove the **AI generate text** and **Rename** steps if you'd rather keep the names ShareX gives.
- Only tag with tags you already have: set **When no tag fits** to skip instead of suggesting new ones.
- Run it on a local model: Ollama with a vision model keeps screenshots on your own hardware.
