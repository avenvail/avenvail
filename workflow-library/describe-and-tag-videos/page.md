---
title: Find videos by what's in them
summary: Describe what each new video shows from a clear frame near its start, save the description as a searchable attachment, and tag the video, so search finds clips by what's in them.
related: [describe-and-tag-images, tag-recordings-by-topic, subtitles-for-videos]
---

Automatically describe what each new video shows and tag it, so searching your library for "beach" or "birthday cake" finds the clip.

A video's name rarely says what's in it. This takes a clear, typical frame from near the start on your own media worker, and only that picture goes to AI, never the video. Pair it with [Subtitles for new videos](/workflows/subtitles-for-videos) or automatic transcription so search covers what's said as well as what's shown.

## Make it yours

- Use a local model: pick an Ollama connection with a vision model, and the frame never leaves your network.
- Describe a later moment: in **Extract video frame**, set **Frame** to **Part way through** and a **Percentage**, such as 50.
- Only suggest your own tags: in **AI suggest tags**, set **When no tag fits** to leave the video untagged, and choose the tags it may use.

## Set it up

- Start the [media worker](https://docs.avenvail.dev/media/setup) and add its connection, and add an AI connection with a vision-capable model, before you turn this on.
- Videos already in your library aren't described until you run the workflow on them. Select them in **Files**, right-click and choose **Send to workflow**.
