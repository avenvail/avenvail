---
title: Shrink phone videos as you upload them
summary: Compress every uploaded video as H.265 at most 1080p before it's saved, so 4K phone clips take a fraction of the space. Videos that wouldn't get smaller are kept as they are.
related: [make-videos-play-everywhere, optimize-screenshots, sort-videos-by-length]
---

Automatically compress every video you upload before it's saved, as H.265 and at most 1080p, so a library of phone clips takes a fraction of the space.

A minute of 4K video from a phone is around 400 MB. At 1080p and H.265 it usually looks the same on a phone or a laptop at a tenth of that. Avenvail keeps whichever is smaller, so videos that were already compact aren't touched. No AI; the video never leaves your server.

## Make it yours

- Keep 4K: set **Longest side, in pixels** to 3840, and it only compresses. Keeping 4K HDR as H.265 needs more memory than the media worker has by default: set `AVENVAIL_MEDIA_MEMORY=3g` (see [memory per codec](https://docs.avenvail.dev/media/setup#memory-per-codec)).
- Pick **H.264** under **Codec** when the videos must play on old devices, or **AV1** for the smallest files when encoding time doesn't matter.
- Trim long recordings: add **Trim video** before **Resize video** with a **Length**, such as 5 minutes. Bind its **Workflow content** to the upload, as Resize video's is now, then point **Resize video** at Trim video's result.

## Set it up

- Start the [media worker](https://docs.avenvail.dev/media/setup) and add its connection before you turn this on. An upload shows up once it's compressed, which takes about as long as the video plays on a small server, and longer for 4K.
- If the media worker is off or can't read a video, the upload waits in **Quarantine** instead of being lost. Pair this with [Notify me when an upload is quarantined](/workflows/notify-on-quarantine) to hear about it.
- It runs on uploads only; videos already in your library stay as they are.
