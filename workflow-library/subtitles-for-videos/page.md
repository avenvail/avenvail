---
title: Subtitles for new videos
summary: Transcribe each new video on your own server and save an SRT subtitle file next to it, for a video editor, Plex or Jellyfin.
related: [sort-videos-by-length, tag-recordings-by-topic]
---

Automatically get subtitles for every video you upload to Videos: Avenvail transcribes what's said, with the time of every line, and saves an `.srt` file with the same name next to the video. Video editors, VLC, Plex and Jellyfin pick it up as a subtitle track.

The transcript also stays with the video, so search finds it by what was said, the player shows it as captions, and you can correct a line on the video's **Transcript** tab and download the subtitles again. Videos without speech are tagged *No speech* instead of getting an empty file.

## Make it yours

- Subtitles for the web: set the **Save subtitles** step's format to **WebVTT**, which browsers and HTML5 players read.
- English subtitles for videos in any language: turn on **Translate to English** during setup. It needs a model that can translate, such as *small*.
- Keep subtitles apart from the videos: choose a folder, such as *Subtitles*, in the **Save subtitles** step.
- Subtitles for every video, not only one folder: remove the folder from the trigger.

## Set it up

- Add a transcription connection, such as [Avenvail Transcription](https://docs.avenvail.dev/transcription/setup), or leave the template's connection empty to use the one set for the instance. Subtitles need timestamps, which Avenvail Transcription, Whisper models and most speech-to-text servers give.
- Set **Spoken language** when all your videos are in one language: detection can mistake a quiet start or music for another language.
