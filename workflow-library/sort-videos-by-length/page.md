---
title: Sort phone videos into clips and longer recordings
summary: Tag short videos "clip" and file them in Clips, and move longer recordings to Videos, using the length Avenvail reads from each video.
related: [organize-files-by-type, send-photos-to-immich]
---

Automatically file short videos in Clips with the tag "clip", and longer recordings in Videos, by how long each one plays.

Useful when a phone or a sync tool drops every video in one place: quick clips you might share stay apart from the recordings you keep. No AI; the video never leaves your server.

## Make it yours

- Sort by shape instead: replace the **Condition** with a **Switch** on **Orientation** from **Read media metadata**, so portrait videos go to their own folder.
- Only sort one source: set the trigger's **Folder**, such as the folder a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) imports phone videos into.
- Tag 4K recordings: on the path to Videos, add a **Condition** that **Height** is at least 2160, with **Add tags** on its true path.

## Set it up

- Start the [media worker](https://docs.avenvail.dev/media/setup) and add its connection before you turn this on. Videos uploaded before that are sorted once they've been processed.
- Videos already in your library aren't sorted until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
