---
title: Turn screen recordings into GIFs
summary: Upload a screen recording to Screen recordings and get a looping GIF or animated WebP next to it, ready to drop into a bug report, a pull request, docs or a chat.
related: [optimize-screenshots, post-error-screenshots-to-chat, post-tagged-files-to-chat]
---

Automatically turn every screen recording you upload to Screen recordings into a looping GIF or animated WebP, saved right next to it.

GIFs play inline almost everywhere a video doesn't: GitHub issues and pull requests, docs, wikis, email and chat. Record with ShareX or any screen recorder, upload to the folder, and the animation is waiting there with the same name. No AI; the recording never leaves your server.

## Make it yours

- Pick **Animated WebP** under **Format** for a file many times smaller with better colours. GitHub, Discord, Slack and browsers play it; old email apps don't.
- Use more than the first 30 seconds: in **Make GIF**, set **Longest**, up to 5 minutes, or add **Trim video** before it to pick the part and point **Make GIF** at its result.
- Post it straight away: add **Post file** after **Save file**, reading the **Saved file**, to send the animation to Discord, Slack or Telegram.

## Set it up

- Start the [media worker](https://docs.avenvail.dev/media/setup) and add its connection before you turn this on.
- To have your recorder's files land there on their own, point a [watched folder](https://docs.avenvail.dev/self-hosting/watched-folders) at the folder it saves recordings to, importing into Screen recordings.
