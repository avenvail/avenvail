---
title: Make iPhone videos play on any device
summary: Save an H.264 MP4 copy of every video that isn't one already, such as an iPhone's HEVC or HDR recording, so it plays in any browser and on Windows, and looks right when you share it.
related: [shrink-phone-videos, share-videos-without-location, sort-videos-by-length]
---

Automatically save an H.264 MP4 copy of every new video that isn't one already, so you can send it to anyone and it plays.

iPhones and many Android phones record HEVC, often in HDR. On Windows without the HEVC extension, in Firefox and in many chat apps, those videos don't play at all, and HDR looks washed out where it does. The copy goes in its own folder and the original stays untouched. No AI; the video never leaves your server.

## Make it yours

- Keep only the copy: add **Move to trash** after **Save file**, reading the run's file. Trashed originals can still be restored for 30 days.
- Only convert one source: set the trigger's **Folder**, such as the folder a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) imports phone videos into.
- Share each copy right away: in **Save file**, turn on **Create a share link**, and add **Send notification** with the **Share link** from **Save file**.

## Set it up

- Start the [media worker](https://docs.avenvail.dev/media/setup) and add its connection before you turn this on. Converting takes about as long as the video plays on a small server, and longer for 4K.
- Videos already in your library aren't converted until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
